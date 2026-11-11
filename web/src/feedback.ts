// Feedback (docs/design/feedback.md): the draft, the client's copy of the server's limits (FeedbackContract.cs, which
// decides), the diagnostic context and the API's response shapes. No DOM at import time, so node:test can load it.
import { formatDateTime } from './dateTime.ts'
import { isOneOf, isRecord, isUuid } from './jsonValues.ts'

export const FEEDBACK_CATEGORIES = [
  { value: 'bug', label: 'Bug', hint: 'Something does not work as it should.' },
  { value: 'enhancement', label: 'Enhancement', hint: 'An improvement or a new capability.' },
  { value: 'other', label: 'Other', hint: 'Anything else.' },
] as const
export type FeedbackCategory = typeof FEEDBACK_CATEGORIES[number]['value']
const categoryValues: readonly FeedbackCategory[] = FEEDBACK_CATEGORIES.map((category) => category.value)
export const feedbackCategoryLabel = (value: FeedbackCategory): string => FEEDBACK_CATEGORIES.find((category) => category.value === value)!.label

/** What a submitter sees (FeedbackContract.SubmitterStatuses): Received, then Under review, then Planned, Done or Declined. */
const FEEDBACK_STATUSES = [
  { value: 'received', label: 'Received' },
  { value: 'under_review', label: 'Under review' },
  { value: 'planned', label: 'Planned' },
  { value: 'done', label: 'Done' },
  { value: 'declined', label: 'Declined' },
] as const
export type FeedbackStatus = typeof FEEDBACK_STATUSES[number]['value']
const statusValues: readonly FeedbackStatus[] = FEEDBACK_STATUSES.map((status) => status.value)
export const feedbackStatusLabel = (value: FeedbackStatus): string => FEEDBACK_STATUSES.find((status) => status.value === value)!.label

/** The Administrators' workflow (FeedbackContract.ReviewStates), one tab each. */
export const REVIEW_STATES = [
  { value: 'awaiting_review', label: 'Awaiting review' },
  { value: 'in_discussion', label: 'In discussion' },
  { value: 'ready', label: 'Ready' },
  { value: 'declined', label: 'Declined' },
] as const
export type ReviewState = typeof REVIEW_STATES[number]['value']
const reviewStateValues: readonly ReviewState[] = REVIEW_STATES.map((state) => state.value)
export const reviewStateLabel = (value: ReviewState): string => REVIEW_STATES.find((state) => state.value === value)!.label

/** An overview topic's decision (FeedbackContract.TopicStatuses), copied onto its ready submissions. */
export const TOPIC_STATUSES = [
  { value: 'open', label: 'Open' },
  { value: 'planned', label: 'Planned' },
  { value: 'done', label: 'Done' },
  { value: 'declined', label: 'Declined' },
] as const
export type TopicStatus = typeof TOPIC_STATUSES[number]['value']
export const topicStatusValues: readonly TopicStatus[] = TOPIC_STATUSES.map((status) => status.value)
export const topicStatusLabel = (value: TopicStatus): string => TOPIC_STATUSES.find((status) => status.value === value)!.label

export const MAX_REVIEW_MESSAGE = 8_000
export const MAX_DIRECTION = 4_000
export const MAX_DECLINE_REASON = 2_000

export const MAX_FEEDBACK_BODY = 20_000
export const MAX_ADMIN_NOTE = 4_000
export const MAX_SCREENSHOT_BYTES = 1_048_576
const MAX_SCREENSHOT_TOTAL_BYTES = 16_777_216
export const MAX_SCREENSHOTS = MAX_SCREENSHOT_TOTAL_BYTES / MAX_SCREENSHOT_BYTES
const MAX_SCREENSHOT_SIDE = 16_384
const PNG_SIGNATURE = [137, 80, 78, 71, 13, 10, 26, 10]
/** The bytes a candidate's header check reads: the signature, IHDR's length and type, width and height. */
export const PNG_HEADER_BYTES = 24

export type FeedbackScreenshotSource = 'capture' | 'paste' | 'file'
export type FeedbackScreenshot = Readonly<{ id: string; blob: Blob; name: string; source: FeedbackScreenshotSource; width: number; height: number }>

export type FeedbackDraft = Readonly<{
  category: FeedbackCategory | null
  body: string
  screenshots: readonly FeedbackScreenshot[]
  includeContext: boolean
}>

export const emptyFeedbackDraft = (): FeedbackDraft => ({ category: null, body: '', screenshots: [], includeContext: true })

/** Whether closing would lose anything the user made: the context checkbox alone is not content. */
export const feedbackDraftHasContent = (draft: FeedbackDraft): boolean =>
  draft.category !== null || draft.body.trim().length > 0 || draft.screenshots.length > 0

export const feedbackBytes = (screenshots: readonly { blob: Pick<Blob, 'size'> }[]): number =>
  screenshots.reduce((total, screenshot) => total + screenshot.blob.size, 0)

/** A size against the megabyte limits. Below 0.01 MB it is given in kB, so a small image never reads as "0.00 MB". */
export const formatMegabytes = (bytes: number): string => bytes > 0 && bytes < 10_486
  ? `${Math.max(1, Math.round(bytes / 1024))} kB`
  : `${(bytes / 1_048_576).toFixed(bytes < 1_048_576 ? 2 : 1)} MB`

/**
 * A stored submission's diagnostic details as the Feedback dialog named them when they were sent ("Page", "Browser", …), in
 * that order; a field this client does not know keeps its key, after the known ones.
 */
export function feedbackContextRows(context: Readonly<Record<string, unknown>>): [string, string][] {
  const plain = (value: unknown): string => typeof value === 'object' && value !== null ? JSON.stringify(value) : String(value)
  const viewport = context.viewport as { width?: unknown; height?: unknown } | null | undefined
  const known: Record<string, () => [string, string]> = {
    harnessVersion: () => ['Harness version', plain(context.harnessVersion)],
    route: () => ['Page', plain(context.route)],
    userAgent: () => ['Browser', plain(context.userAgent)],
    viewport: () => ['Window', typeof viewport?.width === 'number' && typeof viewport.height === 'number'
      ? `${viewport.width} × ${viewport.height}${typeof context.devicePixelRatio === 'number' ? ` at ${context.devicePixelRatio}× pixel ratio` : ''}`
      : plain(context.viewport)],
    timestamp: () => ['Time', typeof context.timestamp === 'string' && Number.isFinite(Date.parse(context.timestamp))
      ? formatDateTime(context.timestamp) : plain(context.timestamp)],
    theme: () => ['Theme', plain(context.theme)],
  }
  // `view` repeats the page's first segment, and the pixel ratio is part of Window when the window is there.
  const folded = new Set(['view', ...('viewport' in context ? ['devicePixelRatio'] : [])])
  const rows = Object.keys(known).filter((key) => key in context).map((key) => known[key]!())
  for (const [key, value] of Object.entries(context)) if (!(key in known) && !folded.has(key)) rows.push([key, plain(value)])
  return rows
}

export type FeedbackFieldErrors = Partial<Record<'category' | 'body' | 'screenshots', string>>

/** What the server would refuse in this draft, by field. Empty when it may be sent. */
export function validateFeedbackDraft(draft: FeedbackDraft): FeedbackFieldErrors {
  const errors: FeedbackFieldErrors = {}
  if (draft.category === null || !categoryValues.includes(draft.category)) errors.category = 'Choose a category.'
  const body = draft.body.trim()
  if (body.length === 0) errors.body = 'Describe your feedback.'
  else if (body.length > MAX_FEEDBACK_BODY) errors.body = `Feedback may be at most ${MAX_FEEDBACK_BODY.toLocaleString('en-US')} characters (now ${body.length.toLocaleString('en-US')}).`
  else if (body.includes('\0')) errors.body = 'Feedback cannot contain NUL characters.'
  if (draft.screenshots.length > MAX_SCREENSHOTS) errors.screenshots = `Attach at most ${MAX_SCREENSHOTS} screenshots.`
  else if (feedbackBytes(draft.screenshots) > MAX_SCREENSHOT_TOTAL_BYTES) errors.screenshots = 'Screenshots may total at most 16 MB.'
  return errors
}

/** A candidate's PNG header, read before it is admitted: null when it is acceptable, else why not. */
export function pngHeaderProblem(name: string, size: number, header: Uint8Array): string | null {
  if (size === 0) return `${name} is empty.`
  if (PNG_SIGNATURE.some((byte, index) => header[index] !== byte)) return `${name} is not a PNG image. Only PNG screenshots are accepted.`
  if (size > MAX_SCREENSHOT_BYTES) return `${name} is ${formatMegabytes(size)}; each screenshot may be at most 1 MB.`
  const view = new DataView(header.buffer, header.byteOffset, header.byteLength)
  if (header.length < PNG_HEADER_BYTES || view.getUint32(8) !== 13 || String.fromCharCode(...header.subarray(12, 16)) !== 'IHDR')
    return `${name} is not a valid PNG image.`
  const width = view.getUint32(16), height = view.getUint32(20)
  if (width === 0 || height === 0 || width > MAX_SCREENSHOT_SIDE || height > MAX_SCREENSHOT_SIDE || width * height > 64 * 1024 * 1024)
    return `${name} is ${width}×${height} pixels; screenshots may be at most ${MAX_SCREENSHOT_SIDE.toLocaleString('en-US')} pixels per side and 64 megapixels.`
  return null
}

const pngDimensions = (header: Uint8Array): { width: number, height: number } => {
  const view = new DataView(header.buffer, header.byteOffset, header.byteLength)
  return { width: view.getUint32(16), height: view.getUint32(20) }
}

export type ScreenshotCandidate = Readonly<{ id: string; blob: Blob; name: string; source: FeedbackScreenshotSource; header: Uint8Array }>

/**
 * Admits candidates in order onto the draft's screenshots: each must pass its header check and fit the count and total
 * limits with those before it. Returns the new list and one message per refused candidate.
 */
export function admitScreenshots(existing: readonly FeedbackScreenshot[], candidates: readonly ScreenshotCandidate[]):
  { screenshots: FeedbackScreenshot[], refusals: string[] } {
  const screenshots = [...existing]
  const refusals: string[] = []
  for (const candidate of candidates) {
    const problem = pngHeaderProblem(candidate.name, candidate.blob.size, candidate.header)
    if (problem) refusals.push(problem)
    else if (screenshots.length >= MAX_SCREENSHOTS) refusals.push(`${candidate.name} was not added: at most ${MAX_SCREENSHOTS} screenshots.`)
    else if (feedbackBytes(screenshots) + candidate.blob.size > MAX_SCREENSHOT_TOTAL_BYTES)
      refusals.push(`${candidate.name} was not added: screenshots may total at most 16 MB.`)
    else screenshots.push({ id: candidate.id, blob: candidate.blob, name: candidate.name, source: candidate.source, ...pngDimensions(candidate.header) })
  }
  return { screenshots, refusals }
}

/** The diagnostic context the dialog shows and, when kept, sends (FeedbackContract.Context accepts exactly these). */
export type FeedbackContext = Readonly<{
  route: string
  view: string
  userAgent: string
  viewport: { width: number; height: number }
  devicePixelRatio: number
  timestamp: string
  theme: string
}>

type ContextSource = {
  location: Pick<Location, 'hash'>
  navigator: Pick<Navigator, 'userAgent'>
  innerWidth: number
  innerHeight: number
  devicePixelRatio: number
  colorScheme: string
  now: Date
}

// The server counts UTF-16 code units and refuses control characters.
const bounded = (value: string, maximum: number): string => value.replace(/\p{Cc}/gu, ' ').slice(0, maximum)

export function feedbackContext(source: ContextSource): FeedbackContext {
  const route = source.location.hash || '#/'
  const view = /^#\/([a-z-]+)/.exec(route)?.[1] ?? 'chat'
  return {
    route: bounded(route, 512),
    view: bounded(view, 64),
    userAgent: bounded(source.navigator.userAgent, 512),
    viewport: { width: Math.max(0, Math.min(100_000, Math.round(source.innerWidth))), height: Math.max(0, Math.min(100_000, Math.round(source.innerHeight))) },
    devicePixelRatio: Math.min(16, Math.max(0.01, Math.round(source.devicePixelRatio * 10_000) / 10_000)),
    timestamp: source.now.toISOString(),
    theme: bounded(source.colorScheme || 'normal', 32),
  }
}

/** The multipart request POST /api/feedback takes. */
export function feedbackForm(draft: FeedbackDraft, context: FeedbackContext | null): FormData {
  const form = new FormData()
  form.append('category', draft.category ?? '')
  form.append('body', draft.body.trim())
  if (draft.includeContext && context) form.append('context', JSON.stringify(context))
  draft.screenshots.forEach((screenshot, index) => form.append('screenshots', screenshot.blob, `screenshot-${index + 1}.png`))
  return form
}

// Responses.

export type FeedbackSubmitter = Readonly<{ id: string; displayName: string; username: string }>
/** The latest curator analysis's verdict and summary, and the submission's most relevant curation job. */
export type FeedbackCurationBrief = Readonly<{ verdict: string | null; summary: string | null; jobKind: string | null; jobState: string | null }>
export type FeedbackSummary = Readonly<{
  id: string
  category: FeedbackCategory
  excerpt: string
  /** The submitter's status; an Administrator works from reviewState. */
  status: FeedbackStatus
  screenshotCount: number
  createdAt: string
  updatedAt: string
  /** Administrator fields: null in a submitter's own view. */
  submitter: FeedbackSubmitter | null
  reviewState: ReviewState | null
  resolution: string | null
  revision: number | null
  curation: FeedbackCurationBrief | null
  topicId: string | null
}>
export type FeedbackScreenshotView = Readonly<{ id: string; ordinal: number; width: number; height: number; byteLength: number; url: string }>
export type FeedbackDetail = Readonly<{
  summary: FeedbackSummary
  body: string
  context: Record<string, unknown> | null
  adminNote: string | null
  stateChangedBy: string | null
  stateChangedAt: string | null
  own: boolean
  screenshots: readonly FeedbackScreenshotView[]
}>
export type FeedbackPage = Readonly<{ items: readonly FeedbackSummary[]; nextBefore: string | null }>

export const isId = isUuid
export const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isInteger(value) && value >= 0
export const isStamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
export const invalid = (what: string): never => { throw new Error(`The server's ${what} could not be read.`) }

const optionalText = (value: unknown): value is string | null => value === null || typeof value === 'string'

export type CurationProvider = Readonly<{ id: string; name: string; model: string; leavesNetwork: boolean }>
export type FeedbackAdminSummary = Readonly<{
  awaitingReview: number
  inDiscussion: number
  ready: number
  declined: number
  topics: number
  failedJobs: number
  pendingJobs: number
  curation: Readonly<{ configured: boolean; paused: boolean; reason: string | null; provider: CurationProvider | null }>
}>

/** An Administrator's summary (`GET /api/admin/feedback/summary`): the tab counts and whether curation can run. Here, not in
 * feedbackCuration.ts, because the shell's awaiting-review badge reads it on every page. */
export function decodeFeedbackAdminSummary(value: unknown): FeedbackAdminSummary {
  if (!isRecord(value) || !isCount(value.awaitingReview) || !isCount(value.inDiscussion) || !isCount(value.ready) || !isCount(value.declined)
    || !isCount(value.topics) || !isCount(value.failedJobs) || !isCount(value.pendingJobs) || !isRecord(value.curation))
    return invalid('feedback summary')
  const curation = value.curation
  if (typeof curation.configured !== 'boolean' || typeof curation.paused !== 'boolean' || !optionalText(curation.reason)) return invalid('curation state')
  const provider = curation.provider
  if (!(provider === null || isRecord(provider) && isId(provider.id) && typeof provider.name === 'string' && typeof provider.model === 'string' && typeof provider.leavesNetwork === 'boolean'))
    return invalid('curation provider')
  return {
    awaitingReview: value.awaitingReview, inDiscussion: value.inDiscussion, ready: value.ready, declined: value.declined, topics: value.topics,
    failedJobs: value.failedJobs, pendingJobs: value.pendingJobs,
    curation: {
      configured: curation.configured, paused: curation.paused, reason: curation.reason,
      provider: provider === null ? null : { id: provider.id as string, name: provider.name as string, model: provider.model as string, leavesNetwork: provider.leavesNetwork as boolean },
    },
  }
}

function decodeCurationBrief(value: unknown): FeedbackCurationBrief | null {
  if (value === null || value === undefined) return null
  if (!isRecord(value) || !optionalText(value.verdict) || !optionalText(value.summary) || !optionalText(value.jobKind) || !optionalText(value.jobState))
    return invalid('feedback curation')
  return { verdict: value.verdict, summary: value.summary, jobKind: value.jobKind, jobState: value.jobState }
}

function decodeFeedbackSummary(value: unknown): FeedbackSummary {
  if (!isRecord(value) || !isId(value.id) || !isOneOf(categoryValues, value.category) || typeof value.excerpt !== 'string'
    || !isOneOf(statusValues, value.status) || !isCount(value.screenshotCount) || !isStamp(value.createdAt) || !isStamp(value.updatedAt)
    || !(value.reviewState === null || value.reviewState === undefined || isOneOf(reviewStateValues, value.reviewState))
    || !(value.resolution === null || value.resolution === undefined || typeof value.resolution === 'string')
    || !(value.topicId === null || value.topicId === undefined || isId(value.topicId))
    || !(value.revision === null || isCount(value.revision)))
    return invalid('feedback entry')
  const submitter = value.submitter
  if (!(submitter === null || isRecord(submitter) && isId(submitter.id) && typeof submitter.displayName === 'string' && typeof submitter.username === 'string'))
    return invalid('feedback submitter')
  return {
    id: value.id, category: value.category, excerpt: value.excerpt, status: value.status, screenshotCount: value.screenshotCount,
    createdAt: value.createdAt, updatedAt: value.updatedAt, revision: value.revision,
    reviewState: (value.reviewState ?? null) as ReviewState | null, resolution: (value.resolution ?? null) as string | null,
    curation: decodeCurationBrief(value.curation), topicId: (value.topicId ?? null) as string | null,
    submitter: submitter === null ? null : { id: submitter.id as string, displayName: submitter.displayName as string, username: submitter.username as string },
  }
}

export function decodeFeedbackPage(value: unknown): FeedbackPage {
  if (!isRecord(value) || !Array.isArray(value.items) || !(value.nextBefore === null || isId(value.nextBefore))) return invalid('feedback list')
  return { items: value.items.map(decodeFeedbackSummary), nextBefore: value.nextBefore }
}

export function decodeFeedbackDetail(value: unknown): FeedbackDetail {
  if (!isRecord(value) || typeof value.body !== 'string' || !(value.context === null || isRecord(value.context))
    || !(value.adminNote === null || typeof value.adminNote === 'string') || !(value.stateChangedBy === null || typeof value.stateChangedBy === 'string')
    || !(value.stateChangedAt === null || isStamp(value.stateChangedAt)) || typeof value.own !== 'boolean' || !Array.isArray(value.screenshots))
    return invalid('feedback')
  const summary = decodeFeedbackSummary(value.summary)
  const screenshots = value.screenshots.map((shot): FeedbackScreenshotView => {
    if (!isRecord(shot) || !isId(shot.id) || !isCount(shot.ordinal) || !isCount(shot.width) || !isCount(shot.height) || !isCount(shot.byteLength)
      || shot.url !== `/api/feedback/${summary.id}/screenshots/${shot.id}`) return invalid('feedback screenshot')
    return { id: shot.id, ordinal: shot.ordinal, width: shot.width, height: shot.height, byteLength: shot.byteLength, url: shot.url }
  })
  return { summary, body: value.body, context: value.context, adminNote: value.adminNote, stateChangedBy: value.stateChangedBy,
    stateChangedAt: value.stateChangedAt, own: value.own, screenshots }
}

export const feedbackPaths = {
  submit: '/api/feedback',
  own: (before: string | null) => `/api/feedback${before ? `?before=${before}` : ''}`,
  detail: (id: string) => `/api/feedback/${id}`,
  all: (filter: { category: FeedbackCategory | null; state: ReviewState | null }, before: string | null) => {
    const query = new URLSearchParams()
    if (filter.category) query.set('category', filter.category)
    if (filter.state) query.set('state', filter.state)
    if (before) query.set('before', before)
    const text = query.toString()
    return `/api/admin/feedback${text ? `?${text}` : ''}`
  },
  summary: '/api/admin/feedback/summary',
  review: (id: string) => `/api/admin/feedback/${id}/review`,
  note: (id: string) => `/api/admin/feedback/${id}/note`,
  messages: (id: string) => `/api/admin/feedback/${id}/messages`,
  ready: (id: string) => `/api/admin/feedback/${id}/ready`,
  decline: (id: string) => `/api/admin/feedback/${id}/decline`,
  reopen: (id: string) => `/api/admin/feedback/${id}/reopen`,
  retry: (jobId: string) => `/api/admin/feedback/jobs/${jobId}/retry`,
  topics: '/api/admin/feedback/topics',
  topic: (id: string) => `/api/admin/feedback/topics/${id}`,
  topicStatus: (id: string) => `/api/admin/feedback/topics/${id}/status`,
  merge: (id: string) => `/api/admin/feedback/topics/${id}/merge`,
  split: (id: string) => `/api/admin/feedback/topics/${id}/split`,
  refresh: '/api/admin/feedback/overview/refresh',
} as const

/** How often an Administrator's count of feedback awaiting review is reread while the page is visible. */
export const FEEDBACK_COUNT_POLL_MS = 60_000
