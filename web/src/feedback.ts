// Feedback (docs/design/feedback.md): the draft, the client's copy of the server's limits (FeedbackContract.cs, which
// decides), the diagnostic context and the API's response shapes. No DOM at import time, so node:test can load it.
import { isOneOf, isRecord } from './jsonValues.ts'

export const FEEDBACK_CATEGORIES = [
  { value: 'bug', label: 'Bug', hint: 'Something does not work as it should.' },
  { value: 'enhancement', label: 'Enhancement', hint: 'An improvement or a new capability.' },
  { value: 'other', label: 'Other', hint: 'Anything else.' },
] as const
export type FeedbackCategory = typeof FEEDBACK_CATEGORIES[number]['value']
const categoryValues: readonly FeedbackCategory[] = FEEDBACK_CATEGORIES.map((category) => category.value)
export const feedbackCategoryLabel = (value: FeedbackCategory): string => FEEDBACK_CATEGORIES.find((category) => category.value === value)!.label

export const FEEDBACK_STATUSES = [
  { value: 'new', label: 'New' },
  { value: 'triaged', label: 'Triaged' },
  { value: 'planned', label: 'Planned' },
  { value: 'done', label: 'Done' },
  { value: 'declined', label: 'Declined' },
  { value: 'duplicate', label: 'Duplicate' },
] as const
export type FeedbackStatus = typeof FEEDBACK_STATUSES[number]['value']
const statusValues: readonly FeedbackStatus[] = FEEDBACK_STATUSES.map((status) => status.value)
export const feedbackStatusLabel = (value: FeedbackStatus): string => FEEDBACK_STATUSES.find((status) => status.value === value)!.label

export const MAX_FEEDBACK_BODY = 20_000
export const MAX_ADMIN_NOTE = 4_000
export const MAX_SCREENSHOT_BYTES = 1_048_576
export const MAX_SCREENSHOT_TOTAL_BYTES = 16_777_216
export const MAX_SCREENSHOTS = MAX_SCREENSHOT_TOTAL_BYTES / MAX_SCREENSHOT_BYTES
export const MAX_SCREENSHOT_SIDE = 16_384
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

export const formatMegabytes = (bytes: number): string => `${(bytes / 1_048_576).toFixed(bytes < 1_048_576 ? 2 : 1)} MB`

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

export const pngDimensions = (header: Uint8Array): { width: number, height: number } => {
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
export type FeedbackSummary = Readonly<{
  id: string
  category: FeedbackCategory
  excerpt: string
  status: FeedbackStatus
  screenshotCount: number
  createdAt: string
  updatedAt: string
  /** Administrator fields: null in a submitter's own view. */
  submitter: FeedbackSubmitter | null
  duplicateOf: string | null
  revision: number | null
}>
export type FeedbackScreenshotView = Readonly<{ id: string; ordinal: number; width: number; height: number; byteLength: number; url: string }>
export type FeedbackDetail = Readonly<{
  summary: FeedbackSummary
  body: string
  context: Record<string, unknown> | null
  adminNote: string | null
  statusChangedBy: string | null
  statusChangedAt: string | null
  own: boolean
  screenshots: readonly FeedbackScreenshotView[]
}>
export type FeedbackPage = Readonly<{ items: readonly FeedbackSummary[]; nextBefore: string | null; newCount: number | null }>

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const isId = (value: unknown): value is string => typeof value === 'string' && uuid.test(value)
const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isInteger(value) && value >= 0
const isStamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
const invalid = (what: string): never => { throw new Error(`The server's ${what} could not be read.`) }

export function decodeFeedbackSummary(value: unknown): FeedbackSummary {
  if (!isRecord(value) || !isId(value.id) || !isOneOf(categoryValues, value.category) || typeof value.excerpt !== 'string'
    || !isOneOf(statusValues, value.status) || !isCount(value.screenshotCount) || !isStamp(value.createdAt) || !isStamp(value.updatedAt)
    || !(value.duplicateOf === null || isId(value.duplicateOf)) || !(value.revision === null || isCount(value.revision)))
    return invalid('feedback entry')
  const submitter = value.submitter
  if (!(submitter === null || isRecord(submitter) && isId(submitter.id) && typeof submitter.displayName === 'string' && typeof submitter.username === 'string'))
    return invalid('feedback submitter')
  return {
    id: value.id, category: value.category, excerpt: value.excerpt, status: value.status, screenshotCount: value.screenshotCount,
    createdAt: value.createdAt, updatedAt: value.updatedAt, duplicateOf: value.duplicateOf, revision: value.revision,
    submitter: submitter === null ? null : { id: submitter.id as string, displayName: submitter.displayName as string, username: submitter.username as string },
  }
}

export function decodeFeedbackPage(value: unknown): FeedbackPage {
  if (!isRecord(value) || !Array.isArray(value.items) || !(value.nextBefore === null || isId(value.nextBefore))
    || !(value.newCount === null || value.newCount === undefined || isCount(value.newCount))) return invalid('feedback list')
  return { items: value.items.map(decodeFeedbackSummary), nextBefore: value.nextBefore, newCount: value.newCount ?? null }
}

export function decodeFeedbackDetail(value: unknown): FeedbackDetail {
  if (!isRecord(value) || typeof value.body !== 'string' || !(value.context === null || isRecord(value.context))
    || !(value.adminNote === null || typeof value.adminNote === 'string') || !(value.statusChangedBy === null || typeof value.statusChangedBy === 'string')
    || !(value.statusChangedAt === null || isStamp(value.statusChangedAt)) || typeof value.own !== 'boolean' || !Array.isArray(value.screenshots))
    return invalid('feedback')
  const summary = decodeFeedbackSummary(value.summary)
  const screenshots = value.screenshots.map((shot): FeedbackScreenshotView => {
    if (!isRecord(shot) || !isId(shot.id) || !isCount(shot.ordinal) || !isCount(shot.width) || !isCount(shot.height) || !isCount(shot.byteLength)
      || shot.url !== `/api/feedback/${summary.id}/screenshots/${shot.id}`) return invalid('feedback screenshot')
    return { id: shot.id, ordinal: shot.ordinal, width: shot.width, height: shot.height, byteLength: shot.byteLength, url: shot.url }
  })
  return { summary, body: value.body, context: value.context, adminNote: value.adminNote, statusChangedBy: value.statusChangedBy,
    statusChangedAt: value.statusChangedAt, own: value.own, screenshots }
}

export function decodeFeedbackNewCount(value: unknown): number {
  if (!isRecord(value) || !isCount(value.newCount)) return invalid('feedback summary')
  return value.newCount
}

export const feedbackPaths = {
  submit: '/api/feedback',
  own: (before: string | null) => `/api/feedback${before ? `?before=${before}` : ''}`,
  detail: (id: string) => `/api/feedback/${id}`,
  all: (filter: { category: FeedbackCategory | null; status: FeedbackStatus | null }, before: string | null) => {
    const query = new URLSearchParams()
    if (filter.category) query.set('category', filter.category)
    if (filter.status) query.set('status', filter.status)
    if (before) query.set('before', before)
    const text = query.toString()
    return `/api/admin/feedback${text ? `?${text}` : ''}`
  },
  summary: '/api/admin/feedback/summary',
  update: (id: string) => `/api/admin/feedback/${id}`,
} as const

/** How often an Administrator's count of new feedback is reread while the page is visible. */
export const FEEDBACK_COUNT_POLL_MS = 60_000
