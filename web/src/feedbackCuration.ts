// Feedback curation for Administrators (docs/design/feedback.md section 7): the summary with the tab counts and whether
// curation can run, the review thread with the curator's analyses, and the overview topics. Strict decoders: the curator's
// text is model output, shown only as text by React, and its links only when they are http(s).
import { isRecord } from './jsonValues.ts'
import { invalid, isCount, isId, isStamp, topicStatusValues, type TopicStatus } from './feedback.ts'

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

const text = (value: unknown): value is string => typeof value === 'string'
const optional = (value: unknown): value is string | null => value === null || typeof value === 'string'

export function decodeFeedbackAdminSummary(value: unknown): FeedbackAdminSummary {
  if (!isRecord(value) || !isCount(value.awaitingReview) || !isCount(value.inDiscussion) || !isCount(value.ready) || !isCount(value.declined)
    || !isCount(value.topics) || !isCount(value.failedJobs) || !isCount(value.pendingJobs) || !isRecord(value.curation))
    return invalid('feedback summary')
  const curation = value.curation
  if (typeof curation.configured !== 'boolean' || typeof curation.paused !== 'boolean' || !optional(curation.reason)) return invalid('curation state')
  const provider = curation.provider
  if (!(provider === null || isRecord(provider) && isId(provider.id) && text(provider.name) && text(provider.model) && typeof provider.leavesNetwork === 'boolean'))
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

export type SourceRef = Readonly<{ path: string; startLine: number; endLine: number; note: string }>
export type WebLink = Readonly<{ url: string; title: string }>
export type CuratorAnalysis = Readonly<{
  summary: string
  verdict: string
  verdictReason: string
  severity: string
  size: string
  areas: readonly string[]
  analysis: string
  sources: readonly SourceRef[]
  links: readonly WebLink[]
  related: readonly { feedbackId: string; reason: string }[]
  relatedTopics: readonly { topicId: string; reason: string }[]
}>

/** Only http(s) links are shown as links; anything else (javascript:, data:) is not. */
export const isWebLink = (value: string): boolean => {
  try { return ['http:', 'https:'].includes(new URL(value).protocol) } catch { return false }
}

const list = <T>(value: unknown, item: (entry: unknown) => T): T[] => Array.isArray(value) ? value.map(item) : invalid('curator analysis')

const sources = (value: unknown): SourceRef[] => list(value, (entry) => {
  if (!isRecord(entry) || !text(entry.path) || !isCount(entry.startLine) || !isCount(entry.endLine) || !text(entry.note)) return invalid('source reference')
  return { path: entry.path, startLine: entry.startLine, endLine: entry.endLine, note: entry.note }
})

const links = (value: unknown): WebLink[] => list(value, (entry) => {
  if (!isRecord(entry) || !text(entry.url) || !text(entry.title)) return invalid('link')
  return { url: entry.url, title: entry.title }
})

export function decodeAnalysis(value: unknown): CuratorAnalysis {
  if (!isRecord(value) || !text(value.summary) || !text(value.verdict) || !text(value.verdictReason) || !text(value.severity) || !text(value.size)
    || !text(value.analysis)) return invalid('curator analysis')
  return {
    summary: value.summary, verdict: value.verdict, verdictReason: value.verdictReason, severity: value.severity, size: value.size,
    areas: list(value.areas, (area) => text(area) ? area : invalid('area')), analysis: value.analysis,
    sources: sources(value.sources), links: links(value.links),
    related: list(value.related, (entry) => isRecord(entry) && isId(entry.feedbackId) && text(entry.reason)
      ? { feedbackId: entry.feedbackId, reason: entry.reason } : invalid('related feedback')),
    relatedTopics: list(value.relatedTopics, (entry) => isRecord(entry) && isId(entry.topicId) && text(entry.reason)
      ? { topicId: entry.topicId, reason: entry.reason } : invalid('related topic')),
  }
}

export const MESSAGE_KINDS = ['triage', 'administrator', 'curator', 'ready', 'declined', 'reopened'] as const
export type ReviewMessageKind = typeof MESSAGE_KINDS[number]
export type ReviewMessage = Readonly<{
  id: string
  sequence: number
  kind: ReviewMessageKind
  author: { id: string; displayName: string | null } | null
  body: string | null
  analysis: CuratorAnalysis | null
  provider: string | null
  model: string | null
  steps: number | null
  promptTokens: number | null
  completionTokens: number | null
  createdAt: string
}>
export type CurationJob = Readonly<{ id: string; kind: string; state: 'pending' | 'running' | 'failed'; attempts: number; availableAt: string; lastError: string | null }>
export type FeedbackReview = Readonly<{
  messages: readonly ReviewMessage[]
  jobs: readonly CurationJob[]
  topic: { id: string; title: string | null } | null
  direction: string | null
  declineReason: string | null
  readySequence: number | null
  /** The submission's revision this thread belongs to: actions are taken against it. */
  revision: number
}>

const optionalCount = (value: unknown): value is number | null => value === null || isCount(value)

export function decodeReview(value: unknown): FeedbackReview {
  if (!isRecord(value) || !Array.isArray(value.messages) || !Array.isArray(value.jobs) || !optional(value.direction) || !optional(value.declineReason)
    || !optionalCount(value.readySequence) || !isCount(value.revision)) return invalid('review')
  const messages = value.messages.map((entry): ReviewMessage => {
    if (!isRecord(entry) || !isId(entry.id) || !isCount(entry.sequence) || !MESSAGE_KINDS.includes(entry.kind as ReviewMessageKind)
      || !optional(entry.body) || !optional(entry.provider) || !optional(entry.model) || !optionalCount(entry.steps)
      || !optionalCount(entry.promptTokens) || !optionalCount(entry.completionTokens) || !isStamp(entry.createdAt)) return invalid('review message')
    const author = entry.author
    if (!(author === null || isRecord(author) && isId(author.id) && optional(author.displayName))) return invalid('message author')
    return {
      id: entry.id, sequence: entry.sequence, kind: entry.kind as ReviewMessageKind, body: entry.body,
      author: author === null ? null : { id: author.id as string, displayName: author.displayName as string | null },
      analysis: entry.analysis === null ? null : decodeAnalysis(entry.analysis),
      provider: entry.provider, model: entry.model, steps: entry.steps, promptTokens: entry.promptTokens, completionTokens: entry.completionTokens,
      createdAt: entry.createdAt,
    }
  })
  const jobs = value.jobs.map((entry): CurationJob => {
    if (!isRecord(entry) || !isId(entry.id) || !text(entry.kind) || !['pending', 'running', 'failed'].includes(entry.state as string)
      || !isCount(entry.attempts) || !isStamp(entry.availableAt) || !optional(entry.lastError)) return invalid('curation job')
    return { id: entry.id, kind: entry.kind, state: entry.state as CurationJob['state'], attempts: entry.attempts, availableAt: entry.availableAt, lastError: entry.lastError }
  })
  const topic = value.topic
  if (!(topic === null || isRecord(topic) && isId(topic.id) && optional(topic.title))) return invalid('review topic')
  return {
    messages, jobs, topic: topic === null ? null : { id: topic.id as string, title: topic.title as string | null },
    direction: value.direction, declineReason: value.declineReason, readySequence: value.readySequence, revision: value.revision,
  }
}

export type TopicFinding = Readonly<{ text: string; feedbackIds: readonly string[]; sources: readonly SourceRef[]; links: readonly WebLink[] }>
export type TopicContent = Readonly<{
  title: string
  description: string
  category: string
  areas: readonly string[]
  severity: string
  impact: string
  size: string
  findings: readonly TopicFinding[]
}>
export type TopicMember = Readonly<{
  feedbackId: string
  category: string
  excerpt: string
  /** The Administrator's direction from Mark ready, verbatim. */
  direction: string | null
  contribution: string | null
  submitter: string
  screenshotCount: number
  createdAt: string
  joinedAt: string
}>
export type FeedbackTopic = Readonly<{
  id: string
  status: TopicStatus
  version: number
  revision: number
  content: TopicContent
  priority: number
  reports: number
  firstReport: string | null
  lastReport: string | null
  stale: boolean
  createdAt: string
  updatedAt: string
  members: readonly TopicMember[]
}>

const optionalStamp = (value: unknown): value is string | null => value === null || isStamp(value)

export function decodeTopicContent(value: unknown): TopicContent {
  if (!isRecord(value) || !text(value.title) || !text(value.description) || !text(value.category) || !text(value.severity) || !text(value.impact)
    || !text(value.size)) return invalid('topic')
  return {
    title: value.title, description: value.description, category: value.category, severity: value.severity, impact: value.impact, size: value.size,
    areas: list(value.areas, (area) => text(area) ? area : invalid('area')),
    findings: list(value.findings, (entry) => {
      if (!isRecord(entry) || !text(entry.text) || !Array.isArray(entry.feedbackIds) || !entry.feedbackIds.every(isId)) return invalid('finding')
      return { text: entry.text, feedbackIds: entry.feedbackIds as string[], sources: sources(entry.sources), links: links(entry.links) }
    }),
  }
}

export function decodeTopic(value: unknown): FeedbackTopic {
  if (!isRecord(value) || !isId(value.id) || !topicStatusValues.includes(value.status as TopicStatus) || !isCount(value.version) || !isCount(value.revision)
    || !isCount(value.priority) || !isCount(value.reports) || !optionalStamp(value.firstReport) || !optionalStamp(value.lastReport)
    || typeof value.stale !== 'boolean' || !isStamp(value.createdAt) || !isStamp(value.updatedAt) || !Array.isArray(value.members)) return invalid('topic')
  return {
    id: value.id, status: value.status as TopicStatus, version: value.version, revision: value.revision, content: decodeTopicContent(value.content),
    priority: value.priority, reports: value.reports, firstReport: value.firstReport, lastReport: value.lastReport, stale: value.stale,
    createdAt: value.createdAt, updatedAt: value.updatedAt,
    members: value.members.map((entry): TopicMember => {
      if (!isRecord(entry) || !isId(entry.feedbackId) || !text(entry.category) || !text(entry.excerpt) || !optional(entry.direction)
        || !optional(entry.contribution) || !text(entry.submitter) || !isCount(entry.screenshotCount) || !isStamp(entry.createdAt) || !isStamp(entry.joinedAt))
        return invalid('topic member')
      return {
        feedbackId: entry.feedbackId, category: entry.category, excerpt: entry.excerpt, direction: entry.direction, contribution: entry.contribution,
        submitter: entry.submitter, screenshotCount: entry.screenshotCount, createdAt: entry.createdAt, joinedAt: entry.joinedAt,
      }
    }),
  }
}

export function decodeTopics(value: unknown): FeedbackTopic[] {
  if (!isRecord(value) || !Array.isArray(value.topics)) return invalid('overview')
  return value.topics.map(decodeTopic)
}

export type TopicSort = 'priority' | 'reports' | 'recent'
export type TopicFilter = Readonly<{ category: string | null; area: string | null; status: TopicStatus | null }>

/** The overview's order and filters: priority (then reports), reports (then priority), or the latest report first. */
export function arrangeTopics(topics: readonly FeedbackTopic[], sort: TopicSort, filter: TopicFilter): FeedbackTopic[] {
  const matches = topics.filter((topic) => (filter.category === null || topic.content.category === filter.category)
    && (filter.area === null || topic.content.areas.some((area) => area.toLowerCase() === filter.area!.toLowerCase()))
    && (filter.status === null || topic.status === filter.status))
  const latest = (topic: FeedbackTopic) => topic.lastReport ? Date.parse(topic.lastReport) : 0
  const primary = (a: FeedbackTopic, b: FeedbackTopic) => sort === 'priority' ? b.priority - a.priority || b.reports - a.reports
    : sort === 'reports' ? b.reports - a.reports || b.priority - a.priority
      : latest(b) - latest(a)
  return matches.sort((a, b) => primary(a, b) || a.id.localeCompare(b.id))
}

/** Every area named by any topic, case-insensitively once, for the area filter. */
export function topicAreas(topics: readonly FeedbackTopic[]): string[] {
  const areas = new Map<string, string>()
  for (const area of topics.flatMap((topic) => topic.content.areas)) if (!areas.has(area.toLowerCase())) areas.set(area.toLowerCase(), area)
  return [...areas.values()].sort((a, b) => a.localeCompare(b))
}

/** A source reference as people read it: path:start-end. */
export const sourceLabel = (source: SourceRef): string =>
  source.startLine > 0 ? `${source.path}:${source.startLine}${source.endLine > source.startLine ? `-${source.endLine}` : ''}` : source.path

export const VERDICT_LABELS: Readonly<Record<string, string>> = {
  actionable: 'Actionable', needs_information: 'Needs information', not_actionable: 'Not actionable', likely_spam: 'Likely spam',
}
