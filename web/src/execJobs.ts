import { createElement, Fragment, useLayoutEffect, useRef, type ReactNode } from 'react'
import { InteractiveTerminalPanel } from './InteractiveTerminalPanel.ts'
import { statusWords } from './appState.ts'
import type { ExecJob, ExecJobStatus, InteractiveSession } from './appTypes.ts'
import { compactByteCount, compactElapsed } from './byteCount.ts'
import { decodeExecJobScheduling, execJobReadiness } from './execJobScheduling.ts'
import { isRecord } from './jsonValues.ts'
import { KeyboardScrollable } from './messageBody.ts'
import { formatDateTime } from './dateTime.ts'

export type { ExecJob, InteractiveSession } from './appTypes.ts'

export type ExecJobDetail = ExecJob & {
  stdoutTail: string
  stderrTail: string
  stdoutTruncated: boolean
  stderrTruncated: boolean
  stdoutTailAvailable?: boolean | null
  stderrTailAvailable?: boolean | null
  stdoutTailError?: string | null
  stderrTailError?: string | null
}

export function decodeExecJobDetail(value: unknown): ExecJobDetail {
  decodeExecJobScheduling(value)
  if (!isRecord(value) || typeof value.stdoutTail !== 'string' || typeof value.stderrTail !== 'string' ||
      typeof value.stdoutTruncated !== 'boolean' || typeof value.stderrTruncated !== 'boolean')
    throw new Error('Background job output metadata is invalid.')
  for (const stream of ['stdout', 'stderr']) {
    const available = `${stream}TailAvailable`, error = `${stream}TailError`
    if (Object.hasOwn(value, available) && value[available] !== null && typeof value[available] !== 'boolean' ||
        Object.hasOwn(value, error) && value[error] !== null && typeof value[error] !== 'string' ||
        value[available] === true && typeof value[error] === 'string')
      throw new Error('Background job output availability is invalid.')
  }
  return value as ExecJobDetail
}

export type ExecJobDetailRequest = {
  conversationId: string
  jobId: string
  revision: string
}

export function canCancelExecJob(status: ExecJobStatus): boolean {
  return status === 'queued' || status === 'running'
}

export { reconcileExecJobs } from './execJobState.ts'

export function execJobDetailRequestMatches(
  request: ExecJobDetailRequest,
  current: ExecJobDetailRequest | null,
): boolean {
  return current !== null && request.conversationId === current.conversationId &&
    request.jobId === current.jobId && request.revision === current.revision
}

export function execJobDetailRevision(job: ExecJob | null): string {
  return job
    ? `${job.id}:${job.status}:${job.startedAt ?? ''}:${job.completedAt ?? ''}:${job.stdoutBytes}:${job.stderrBytes}:${job.scheduling?.settlement ?? ''}`
    : ''
}

export function execJobDetailPath(conversationId: string, jobId: string): string {
  return `/api/conversations/${encodeURIComponent(conversationId)}` +
    `/exec-jobs/${encodeURIComponent(jobId)}`
}

export function execJobsPath(conversationId: string): string {
  return `/api/conversations/${encodeURIComponent(conversationId)}/exec-jobs`
}

function execJobCancelPath(conversationId: string, jobId: string): string {
  return `${execJobDetailPath(conversationId, jobId)}/cancel`
}

export function requestExecJobSettlement<T>(
  request: (path: string, init: RequestInit) => Promise<T>,
  conversationId: string,
  jobId: string,
): Promise<T> {
  return request(`${execJobDetailPath(conversationId, jobId)}/settle`, { method: 'POST' })
}

export function requestExecJobCancellation<T>(
  request: (path: string, init: RequestInit) => Promise<T>,
  conversationId: string,
  jobId: string,
): Promise<T> {
  return request(execJobCancelPath(conversationId, jobId), { method: 'POST' })
}

export function safeExecJobRelativePath(path: string | null): string | null {
  if (!path || path.startsWith('/') || path.includes('\\') || path.includes('\0')) return null
  const segments = path.split('/')
  if (segments.some((segment) => segment === '' || segment === '.' || segment === '..')) return null
  if (/^[A-Za-z]:$/.test(segments[0] ?? '')) return null
  return path
}

const formatDuration = (job: ExecJob): string | null =>
  job.startedAt && job.completedAt ? compactElapsed(job.startedAt, job.completedAt) : null

function value(label: string, content: ReactNode) {
  return createElement('div', { key: label }, createElement('dt', null, label), createElement('dd', null, content))
}

function output(label: string, text: string, bytes: number, truncated: boolean,
  available: boolean | null | undefined, error: string | null | undefined) {
  return createElement('section', { className: 'job-output', key: label },
    createElement('div', { className: 'job-output-heading' },
      createElement('strong', null, label),
      createElement('span', null, `${compactByteCount(bytes)} recorded · ${truncated ? 'showing bounded tail' : 'no truncation reported'}`),
    ),
    available === false
      ? createElement('p', { role: 'alert', className: 'job-error' },
        `${label} tail unavailable.${error ? ` ${error}` : ''} Recorded byte counts are unchanged; this is not proof of empty output.`)
      : [available == null && createElement('p', { key: 'availability', className: 'muted' },
        `${label} tail availability was not reported.${error ? ` ${error}` : ''}`),
      createElement(KeyboardScrollable, { key: 'tail', as: 'pre', label: `${label} output`, contentKey: text }, text || (available === true
        ? `No ${label.toLowerCase()} output.` : `No ${label.toLowerCase()} tail text was returned.`))],
  )
}

type RuntimeInspectorProps = {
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
  onSettle?: (job: ExecJob) => void
  notice?: string | null
  actionError?: string | null
}

export function RuntimeInspector(props: RuntimeInspectorProps) {
  const { open, jobs, interactiveSessions, onToggle } = props
  const activityCount = jobs.length + interactiveSessions.length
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
      // A collapsed name starts with its visible text (WCAG 2.5.3 label in name).
      'aria-label': open ? 'Collapse Runtime inspector' : `Runtime ${activityCount} activity items, open inspector`,
      className: 'jobs-inspector-toggle',
      onClick: onToggle,
      type: 'button',
    }, open ? '›' : createElement('span', null, 'Runtime ', createElement('b', null, activityCount))),
  ),
  open && createElement('div', { className: 'jobs-inspector-body' }, createElement(RuntimeInspectorBody, props)),
  )
}

/** The Runtime panel's content: interactive terminals, background jobs and the selected job.
 * Also the Runtime pane of the coding inspector. */
export function RuntimeInspectorBody({
  conversationId,
  jobs,
  interactiveSessions,
  selectedJobId,
  detail,
  detailLoading,
  error,
  cancellingJobId,
  onSelect,
  onCancel,
  onSettle,
  notice,
  actionError,
}: Omit<RuntimeInspectorProps, 'open' | 'onToggle'>) {
  const selectedJob = jobs.find((job) => job.id === selectedJobId) ?? null
  const selectedRow = useRef<HTMLButtonElement>(null)
  const jobPanel = useRef<HTMLElement>(null)
  const requestedJob = useRef<string | null>(null)
  // Automatic selection and live updates must not steal focus. An explicit
  // selection should bring the job into reach even below a long command list.
  useLayoutEffect(() => {
    if (requestedJob.current && requestedJob.current === selectedJobId) jobPanel.current?.focus()
    requestedJob.current = null
  }, [conversationId, selectedJobId])
  const duration = selectedJob ? formatDuration(selectedJob) : null
  const stdoutPath = safeExecJobRelativePath(selectedJob?.stdoutPath ?? null)
  const stderrPath = safeExecJobRelativePath(selectedJob?.stderrPath ?? null)
  const activeInteractiveSessions = interactiveSessions.filter((session) => session.status === 'running').length
  return createElement(Fragment, null,
    error && createElement('p', { className: 'job-inspector-error', role: 'alert' }, error),
    actionError && createElement('p', { className: 'job-inspector-error', role: 'alert' }, actionError),
    notice && createElement('p', { className: 'muted jobs-empty', role: 'status' }, notice),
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
          createElement('span', { className: `job-status ${session.status}` }, statusWords(session.status)),
          createElement('span', null, `${session.rows}×${session.columns} · model controlled`),
        ),
        createElement('code', { title: session.command }, session.command),
        createElement('dl', { className: 'job-metadata' },
          value('Terminal', `${index + 1} of ${interactiveSessions.length}`),
          value('Session ID', createElement('code', null, session.sessionId)),
          value('Run ID', createElement('code', null, session.runId)),
          session.nodeLabel ? value('Node', session.nodeLabel) : null,
          value('Started', createElement('time', { dateTime: session.startedAt }, formatDateTime(session.startedAt))),
          value('Terminal output', `${compactByteCount(session.outputBytes)} / 1.0 MiB retained`),
          session.completedAt
            ? value('Completed', createElement('time', { dateTime: session.completedAt }, formatDateTime(session.completedAt)))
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
      : createElement('ul', { 'aria-label': 'Background jobs', className: 'job-list' },
        jobs.map((job) => createElement('li', { key: job.id },
          createElement('button', {
            'aria-current': job.id === selectedJobId ? 'true' : undefined,
            className: 'job-list-row',
            ref: job.id === selectedJobId ? selectedRow : null,
            onClick: () => {
              if (job.id === selectedJobId) jobPanel.current?.focus()
              else requestedJob.current = job.id
              onSelect(job.id)
            },
            type: 'button',
          },
          createElement('span', { className: `job-status ${job.status}` }, statusWords(job.status)),
          createElement('code', null, job.command),
          createElement('small', null,
            `Created ${formatDateTime(job.createdAt)} · ${compactByteCount(job.stdoutBytes)} out · ${compactByteCount(job.stderrBytes)} err`,
          ),
          job.completedAt && createElement('small', { className: 'job-list-terminal' },
            `Completed ${formatDateTime(job.completedAt)}${job.exitCode === null ? '' : ` · exit ${job.exitCode}`}`,
          ),
          ),
        )),
      ),
    selectedJob && createElement('article', { 'aria-label': 'Job details', 'aria-live': 'polite', className: 'job-detail', ref: jobPanel, tabIndex: -1 },
      jobs.length > 1 && createElement('button', {
        className: 'link-button job-list-back',
        onClick: () => selectedRow.current?.focus(),
        type: 'button',
      }, 'Back to jobs'),
      createElement('div', { className: 'job-detail-heading' },
        createElement('div', null,
          createElement('span', { className: `job-status ${selectedJob.status}` }, statusWords(selectedJob.status)),
          createElement(KeyboardScrollable, { as: 'div', label: 'Job command', className: 'job-command', contentKey: selectedJob.command },
            createElement('code', null, selectedJob.command)),
        ),
        canCancelExecJob(selectedJob.status) && createElement('button', {
          className: 'danger-button',
          // One cancel or settle runs at a time (createExecJobActions ignores another).
          disabled: cancellingJobId !== null,
          onClick: () => onCancel(selectedJob),
          type: 'button',
        }, cancellingJobId === selectedJob.id ? 'Cancelling…' : 'Cancel'),
        onSettle && !canCancelExecJob(selectedJob.status) && selectedJob.scheduling?.leaseHeld && createElement('button', {
          disabled: cancellingJobId !== null,
          onClick: () => onSettle(selectedJob),
          type: 'button',
        }, cancellingJobId === selectedJob.id ? 'Confirming settlement…' : 'Confirm stopped processes'),
      ),
      createElement('dl', { className: 'job-metadata' },
        value('Job ID', createElement('code', null, selectedJob.id)),
        selectedJob.nodeLabel ? value('Node', selectedJob.nodeLabel) : null,
        value('Created', createElement('time', { dateTime: selectedJob.createdAt }, formatDateTime(selectedJob.createdAt))),
        value('Readiness', execJobReadiness(selectedJob)),
        selectedJob.scheduling ? value('Lane', selectedJob.scheduling.lane === 'service' ? 'Unlimited service' : 'Finite command') : null,
        selectedJob.scheduling ? value('Lane capacity', selectedJob.scheduling.lane === 'service'
          ? `${selectedJob.scheduling.capacity.serviceRunning} / ${selectedJob.scheduling.capacity.serviceLimit} running; ${selectedJob.scheduling.capacity.serviceOutstanding} reserved`
          : `${selectedJob.scheduling.capacity.finiteRunning} / ${selectedJob.scheduling.capacity.finiteLimit} running`) : null,
        selectedJob.scheduling ? value('Queue', `${selectedJob.scheduling.capacity.queued} / ${selectedJob.scheduling.capacity.queuedLimit} waiting`) : null,
        selectedJob.scheduling?.waitingReason ? value('Waiting for', statusWords(selectedJob.scheduling.waitingReason)) : null,
        selectedJob.scheduling?.settlement ? value('Process settlement', statusWords(selectedJob.scheduling.settlement)) : null,
        selectedJob.scheduling?.capacity.finiteQuarantined !== undefined ? value('Held finite leases', selectedJob.scheduling.capacity.finiteQuarantined) : null,
        selectedJob.scheduling?.capacity.serviceQuarantined !== undefined ? value('Held service leases', selectedJob.scheduling.capacity.serviceQuarantined) : null,
        value('Started', selectedJob.startedAt
          ? createElement('time', { dateTime: selectedJob.startedAt }, formatDateTime(selectedJob.startedAt))
          : 'Not started'),
        value('Completed', selectedJob.completedAt
          ? createElement('time', { dateTime: selectedJob.completedAt }, formatDateTime(selectedJob.completedAt))
          : 'Not completed'),
        duration ? value('Duration', duration) : null,
        selectedJob.exitCode !== null ? value('Exit code', selectedJob.exitCode) : null,
        value('Output', `${compactByteCount(selectedJob.stdoutBytes)} stdout · ${compactByteCount(selectedJob.stderrBytes)} stderr`),
        stdoutPath ? value('stdout relative path', createElement('code', null, stdoutPath)) : null,
        stderrPath ? value('stderr relative path', createElement('code', null, stderrPath)) : null,
      ),
      selectedJob.error && createElement('p', { className: 'job-error', role: 'alert' }, selectedJob.error),
      detailLoading && createElement('p', { className: 'muted job-detail-loading', role: 'status' }, 'Loading output tails…'),
      !detailLoading && detail?.id === selectedJob.id && [
        output('stdout', detail.stdoutTail, selectedJob.stdoutBytes, detail.stdoutTruncated, detail.stdoutTailAvailable, detail.stdoutTailError),
        output('stderr', detail.stderrTail, selectedJob.stderrBytes, detail.stderrTruncated, detail.stderrTailAvailable, detail.stderrTailError),
      ],
    ),
    ),
  )
}
