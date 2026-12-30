import { isRecord, isUuid } from './jsonValues.ts'
type SkillMode = 'disabled' | 'shadow' | 'active'

export const SKILL_LIBRARY_PATH = '/api/skills'
export const SKILL_QUERY_MAX_LENGTH = 160
export type SkillStatus = 'active' | 'shadow' | 'retired'
/** Who wrote a skill: the person ("user", the Mine tab) or learning ("learned"). */
export type SkillOrigin = 'user' | 'learned'
/** `summary`, `origin` and the three times are absent from a server older than this page; absent stays unknown.
 * `expiresAt` is null for the person's own skills, which are never removed automatically. */
export type SkillSummary = {
  id: string; title: string; status: SkillStatus; revision: number
  retirementReason: string | null; originAgentId: string | null; originAgentName: string | null
  summary?: string; lastUsedAt?: string | null; revisedAt?: string; expiresAt?: string | null; origin?: SkillOrigin
  /** Bytes the skill takes when it is sent whole; absent from an older server. */
  deliveredBytes?: number
}
export type SkillCounts = Record<SkillStatus, number>
export type SkillPage = { skills: SkillSummary[]; hasMore: boolean; nextCursor: string | null; counts?: SkillCounts; originCounts?: Record<SkillOrigin, number> }
export type SkillDocument = {
  title: string; summary: string; useWhen: string
  requires: string[]; procedure: string[]; avoid: string[]; verify: string[]; capabilityRequirements: string[]
}
export type SkillDetail = {
  id: string; revision: number; status: SkillStatus; body: string; validation: string
  originAgentId: string | null; originAgentName: string | null
  document?: SkillDocument; origin?: SkillOrigin
}
export type MiningStatus = {
  pending: number; completed: number; failed: number; stale: number; calls: number
  promptTokens: number | null; completionTokens: number | null; unknownUsageCalls: number
  lastFailure?: string | null
  /** Whether a usable skill-learning provider is selected; absent from an older server. */
  learningProviderReady?: boolean
  /** Conversations with nothing in progress that still have something to read (queued past conversations or new work); absent from an older server. */
  waiting?: number
}
export type SkillFilter = { status: SkillStatus | null; query: string }
export type SkillLibraryRequest = <T>(path: string, init?: RequestInit) => Promise<T>
const status = (v: unknown): v is SkillStatus => v === 'active' || v === 'shadow' || v === 'retired'
const revision = (v: unknown): v is number => Number.isSafeInteger(v) && (v as number) > 0
const nullableText = (v: unknown) => v === null || typeof v === 'string'
const count = (n: unknown): n is number => Number.isSafeInteger(n) && (n as number) >= 0
const time = (v: unknown) => typeof v === 'string' && v.length <= 64 && Number.isFinite(Date.parse(v))
const textList = (v: unknown): v is string[] => Array.isArray(v) && v.length <= SKILL_LIST_MAX_ITEMS && v.every(item => typeof item === 'string')
const origin = (v: unknown): v is SkillOrigin => v === 'user' || v === 'learned'

/** A successful write with an unreadable receipt must be reconciled from Mine, never submitted again. */
export function skillSaveReceipt(value: unknown, editingId: string | null): { id: string; changed: boolean } | null {
  if (!isRecord(value) || !isUuid(value.id) || !revision(value.revision)) return null
  if (editingId === null) return { id: value.id, changed: true }
  return value.id === editingId && typeof value.changed === 'boolean' ? { id: value.id, changed: value.changed } : null
}

export const noSkillFilter: SkillFilter = { status: null, query: '' }

export function libraryListPath(after: string | null = null, filter: SkillFilter = noSkillFilter, tab: SkillOrigin | null = null): string {
  if (after !== null && !isUuid(after)) throw new Error('Invalid Skill Library page cursor.')
  const query = filter.query.trim()
  if (query.length > SKILL_QUERY_MAX_LENGTH) throw new Error('Skill Library search text is too long.')
  const parameters = new URLSearchParams()
  if (after) parameters.set('after', after)
  if (filter.status) parameters.set('status', filter.status)
  if (query) parameters.set('query', query)
  if (tab) parameters.set('origin', tab)
  const search = parameters.toString()
  return SKILL_LIBRARY_PATH + (search ? `?${search}` : '')
}
export function librarySkillPath(id: string, action: 'activate' | 'retire' | 'restore' | 'keep' | 'verdict' | null = null): string {
  if (!isUuid(id)) throw new Error('Invalid skill identity.')
  return `${SKILL_LIBRARY_PATH}/${encodeURIComponent(id)}${action ? `/${action}` : ''}`
}
export function decodeSkillPage(value: unknown, after: string | null): SkillPage {
  if (!isRecord(value) || !Array.isArray(value.skills) || value.skills.length > 50 || typeof value.hasMore !== 'boolean')
    throw new Error('Invalid Skill Library response.')
  if (after !== null && !isUuid(after)) throw new Error('Invalid Skill Library page cursor.')
  if (value.counts !== undefined && (!isRecord(value.counts) || !(['active', 'shadow', 'retired'] as const).every(key => count((value.counts as Record<string, unknown>)[key]))))
    throw new Error('Invalid Skill Library counts.')
  if (value.originCounts !== undefined && (!isRecord(value.originCounts) || !(['user', 'learned'] as const).every(key => count((value.originCounts as Record<string, unknown>)[key]))))
    throw new Error('Invalid Skill Library counts.')
  // The server lists by title. A page may not repeat a skill or return the cursor's own skill:
  // either would navigate back to entries already shown.
  const seen = new Set<string>(after === null ? [] : [after.toLowerCase()])
  for (const item of value.skills) {
    if (!isRecord(item) || !isUuid(item.id) || typeof item.title !== 'string' || !status(item.status) ||
        !revision(item.revision) || !nullableText(item.retirementReason) ||
        !(item.originAgentId === null || isUuid(item.originAgentId)) || !nullableText(item.originAgentName) ||
        !(item.summary === undefined || typeof item.summary === 'string') ||
        !(item.lastUsedAt === undefined || item.lastUsedAt === null || time(item.lastUsedAt)) ||
        !(item.revisedAt === undefined || time(item.revisedAt)) || !(item.expiresAt === undefined || item.expiresAt === null || time(item.expiresAt)) ||
        !(item.origin === undefined || origin(item.origin)) ||
        !(item.deliveredBytes === undefined || Number.isSafeInteger(item.deliveredBytes) && (item.deliveredBytes as number) > 0))
      throw new Error('Invalid Skill Library entry.')
    const canonicalId = item.id.toLowerCase()
    if (seen.has(canonicalId)) throw new Error('Skill Library pagination did not advance.')
    seen.add(canonicalId)
  }
  const last = value.skills.at(-1) as SkillSummary | undefined
  if (value.hasMore ? !last || value.nextCursor !== last.id : value.nextCursor !== null)
    throw new Error('Skill Library pagination did not advance.')
  return value as SkillPage
}
function decodeSkillDocument(value: unknown): SkillDocument | undefined {
  if (value === undefined || value === null) return undefined
  if (!isRecord(value) || typeof value.title !== 'string' || typeof value.summary !== 'string' || typeof value.useWhen !== 'string' ||
      !(['requires', 'procedure', 'avoid', 'verify', 'capabilityRequirements'] as const).every(key => textList(value[key])))
    throw new Error('Invalid skill detail response.')
  return value as SkillDocument
}
export function decodeSkillDetail(value: unknown, id: string): SkillDetail {
  if (!isRecord(value) || value.id !== id || !revision(value.revision) || !status(value.status) ||
      typeof value.body !== 'string' || utf8Bytes(value.body) > SKILL_BODY_MAX_BYTES ||
      typeof value.validation !== 'string' || !(value.originAgentId === null || isUuid(value.originAgentId)) || !nullableText(value.originAgentName))
    throw new Error('Invalid skill detail response.')
  decodeSkillDocument(value.document)
  if (!(value.origin === undefined || origin(value.origin))) throw new Error('Invalid skill detail response.')
  return value as SkillDetail
}
export function decodeSkillMode(value: unknown): SkillMode {
  if (!isRecord(value) || !['disabled', 'shadow', 'active'].includes(value.mode as string))
    throw new Error('Invalid skill-mode response.')
  return value.mode as SkillMode
}
export function decodeMiningStatus(value: unknown): MiningStatus {
  if (!isRecord(value) || !['pending', 'completed', 'failed', 'stale', 'calls', 'unknownUsageCalls'].every(key => count(value[key])) ||
      !(value.promptTokens === null || count(value.promptTokens)) || !(value.completionTokens === null || count(value.completionTokens)) ||
      !(value.lastFailure === undefined || nullableText(value.lastFailure)) ||
      !(value.learningProviderReady === undefined || value.learningProviderReady === null || typeof value.learningProviderReady === 'boolean') ||
      !(value.waiting === undefined || count(value.waiting)))
    throw new Error('Invalid Skill Library mining status.')
  return value as MiningStatus
}
export function canActivateSkill(mode: SkillMode | null, detail: SkillDetail | null): boolean {
  return mode === 'active' && detail?.status === 'shadow'
}

/** A per-skill "shadow" status is shown as Learning: stored, not given to agents (the owner-wide mode keeps the name Shadow). */
export const skillStatusLabels: Record<SkillStatus, string> = { active: 'Active', shadow: 'Learning', retired: 'Retired' }

/** What a status means for the agents right now: an active skill is supplied only in Active mode. */
export function skillStatusMeaning(skillStatus: SkillStatus, mode: SkillMode | null): string {
  if (skillStatus === 'retired') return 'Agents no longer receive this skill.'
  if (skillStatus === 'shadow') return mode === 'active'
    ? 'Learning: not given to agents until it recurs in another conversation or you activate it.'
    : 'Learned but not given to agents until you activate it.'
  return mode === 'active' || mode === null ? 'Agents can receive this skill when it fits their task.'
    : 'Active, but no agent receives skills while skill use is not set to Active.'
}

/** A skill that another tab, the retention sweep or a source correction's cleanup already removed (the server's 404). */
export function skillIsGone(failure: unknown): boolean {
  return typeof failure === 'object' && failure !== null && (failure as { status?: unknown }).status === 404
}
export const SKILL_GONE_NOTICE = 'That skill is no longer in the library; the list has been read again.'

/** The row the keyboard focus goes to when `id`'s row leaves the page: the next one, else the one before. */
export function skillNeighbour(skills: readonly { id: string }[], id: string): string | null {
  const index = skills.findIndex(skill => skill.id === id)
  return index < 0 ? null : skills[index + 1]?.id ?? skills[index - 1]?.id ?? null
}

/** Why a window of a conversation counts as out of date. A mode change is not among the reasons: it restarts the window. */
export const MINING_STALE_MEANING = 'The conversation changed, was reset or was removed before learning finished. A changed conversation is read again by itself.'

// An empty later page says nothing about the preceding shared library. This is
// also used after a confirmed delete when the attempted refresh fails.
export function emptySkillPageMessage(after: string | null, refreshNeeded = false, filtered = false, tab: SkillOrigin = 'learned'): string {
  if (refreshNeeded) return 'No skills are shown. Refresh the library to verify the remaining entries.'
  if (after !== null) return 'No skills remain on this page. Return to the first page or refresh the library.'
  return filtered ? 'No skills match this search or filter.' : tab === 'user' ? 'You have not written any skills yet.' : 'No learned skills in your library yet.'
}

// Server diagnostics are fixed codes (`category[:detail]; stage=…; reason=…`).
const miningFailureSummaries: Record<string, string> = {
  invalid_response: 'The learning provider returned a response that did not match the required format.',
  capacity_exceeded: 'The learning response was larger than allowed.',
  capacity_unavailable: 'The learning request did not fit the provider’s context window.',
  provider_context_unavailable: 'The provider did not report its context limits.',
  provider_timeout: 'The learning provider timed out.',
  provider_transport: 'The learning provider could not be reached.',
  provider_unavailable: 'The learning provider was temporarily unavailable.',
  attempts_exhausted: 'Learning stopped after three attempts on the same conversation.',
}
const miningStageLabels: Record<string, string> = { discovery: 'finding routines', distill: 'writing the procedure', distillation: 'writing the procedure', review: 'reviewing the procedure', publish: 'saving the skill' }

/** Words for a mining failure code, or null for a code this page does not know. */
export function describeMiningFailure(code: string): { summary: string; stage: string | null } | null {
  // The bare code is recorded when no enabled provider with the needed capabilities is selected.
  if (code.trim() === 'provider_unavailable')
    return { summary: 'No usable skill-learning provider is selected. An Administrator chooses one in Settings → Connections; then retry.', stage: null }
  const summary = miningFailureSummaries[code.split(/[:;]/, 1)[0]!.trim()]
  if (!summary) return null
  const stage = /(?:^|;)\s*stage=([a-z_]+)/.exec(code)?.[1] ?? null
  return { summary, stage: stage === null ? null : miningStageLabels[stage] ?? stage.replaceAll('_', ' ') }
}

/** Whether mining can still move by itself, so its counters are worth following: work is queued and learning can run. */
export function miningIsMoving(status: MiningStatus | null, mode: SkillMode | null): boolean {
  if (status === null || mode === null || mode === 'disabled' || status.learningProviderReady === false) return false
  return status.pending > 0 || (status.waiting ?? 0) > 0
}

/**
 * What "Retry failed" did. A conversation retries one failed part at a time, and not while another part of it is
 * being learned from, so fewer than all (or none) can be queued; the message says what to do about the rest.
 */
export function describeMiningRetry(retried: number, failed: number): string {
  if (retried === 0) return 'Nothing could be retried just now: those conversations are still being learned from. Use Retry failed again when In progress reaches 0.'
  const queued = `${retried.toLocaleString()} of ${Math.max(failed, retried).toLocaleString()} failed queued for another attempt.`
  return retried < failed ? `${queued} The rest wait their turn; use Retry failed again when these finish.` : queued
}

const DAY = 86_400_000
export type SkillRetention = { text: string; soon: boolean }

/**
 * When the inactivity sweep may remove a skill. A qualifying use renews an active skill, activation renews a
 * shadow one, and nothing renews a retired one. `soon` marks the last two weeks.
 */
export function describeSkillRetention(skill: Pick<SkillSummary, 'status' | 'expiresAt'>, now: number, formatDate: (time: number) => string): SkillRetention | null {
  if (skill.expiresAt === undefined || skill.expiresAt === null) return null
  const expires = Date.parse(skill.expiresAt)
  const renewal = skill.status === 'active' ? ' unless an agent uses it first' : skill.status === 'shadow' ? ' unless you activate it first' : ''
  if (expires <= now) return { text: `Due for automatic removal${renewal}`, soon: true }
  return { text: `Removed automatically after ${formatDate(expires)}${renewal}`, soon: expires - now <= 14 * DAY }
}

/** Splits skill text at `code` spans so commands show as code and everything else stays literal. */
export function skillTextSegments(text: string): { text: string; code: boolean }[] {
  const segments: { text: string; code: boolean }[] = []
  const pattern = /`([^`\n]+)`/g
  let position = 0
  for (let match = pattern.exec(text); match !== null; match = pattern.exec(text)) {
    if (match.index > position) segments.push({ text: text.slice(position, match.index), code: false })
    segments.push({ text: match[1]!, code: true })
    position = match.index + match[0].length
  }
  if (position < text.length) segments.push({ text: text.slice(position), code: false })
  return segments
}

/** The parts of a skill, as learned skills have them (SkillDocument and SkillContract on the server): the form shows
 * one box per part. A list part takes one item per line. Limits are Unicode characters; the whole text agents
 * receive is limited to SKILL_BODY_MAX_BYTES. A learned skill keeps to 8 KiB and 24 lines. */
export type SkillPartKey = keyof SkillDocument
export type SkillPart = { key: SkillPartKey; label: string; help: string; required: boolean; list: boolean; max: number; multiline: boolean }
export const SKILL_BODY_MAX_BYTES = 65_536
export const SKILL_LIST_MAX_ITEMS = 400
/** A larger skill is not sent to an agent by itself: the agent gets a short card and reads the text (SkillForms on the server). */
export const SKILL_CARD_ABOVE_BYTES = 8192
export const skillParts: readonly SkillPart[] = [
  { key: 'title', label: 'Title', help: 'A short name for the method, as the library and the chat box list it.', required: true, list: false, max: 160, multiline: false },
  { key: 'summary', label: 'One-line summary', help: 'What the method achieves, in one sentence.', required: true, list: false, max: 600, multiline: false },
  { key: 'useWhen', label: 'When to use it', help: 'The situation where this method applies; agents also find it by these words.', required: true, list: false, max: 1000, multiline: true },
  { key: 'requires', label: 'Prerequisites', help: 'What must be true or available before starting. One per line; optional.', required: false, list: true, max: 2000, multiline: true },
  { key: 'procedure', label: 'Procedure', help: 'The steps, in order. One step per line; put commands between backticks.', required: true, list: true, max: 2000, multiline: true },
  { key: 'avoid', label: 'What to avoid', help: 'Mistakes and traps to stay clear of. One per line; optional.', required: false, list: true, max: 2000, multiline: true },
  { key: 'verify', label: 'Verification', help: 'How to check the result worked. One check per line.', required: true, list: true, max: 2000, multiline: true },
  { key: 'capabilityRequirements', label: 'Capability requirements', help: 'Tools, access or permissions an agent needs to follow it. One per line; optional.', required: false, list: true, max: 2000, multiline: true },
]

export type SkillForm = Record<SkillPartKey, string>
export const emptySkillForm: SkillForm = { title: '', summary: '', useWhen: '', requires: '', procedure: '', avoid: '', verify: '', capabilityRequirements: '' }

export function formFromDocument(document: SkillDocument): SkillForm {
  return Object.fromEntries(skillParts.map(part => [part.key,
    part.list ? (document[part.key] as string[]).join('\n') : document[part.key] as string])) as SkillForm
}

/** The document a form stands for: text trimmed, list parts split by line with empty lines left out. */
export function documentFromForm(form: SkillForm): SkillDocument {
  const text = (key: SkillPartKey) => form[key].trim()
  const items = (key: SkillPartKey) => form[key].split(/\r?\n/).map(line => line.trim()).filter(line => line.length > 0)
  return {
    title: text('title'), summary: text('summary'), useWhen: text('useWhen'), requires: items('requires'),
    procedure: items('procedure'), avoid: items('avoid'), verify: items('verify'), capabilityRequirements: items('capabilityRequirements'),
  }
}

/** The text agents receive, as the server renders it (SkillContract.Render). */
export function renderSkillBody(document: SkillDocument): string {
  let body = `# ${document.title}\n\n${document.summary}\n\n## Use when\n${document.useWhen}\n`
  const section = (heading: string, items: string[]) => {
    if (items.length === 0) return
    body += `\n## ${heading}\n` + items.map(item => `- ${item}\n`).join('')
  }
  section('Prerequisites', document.requires)
  section('Procedure', document.procedure)
  section('Avoid', document.avoid)
  section('Verification', document.verify)
  section('Capability requirements', document.capabilityRequirements)
  return body.trimEnd()
}

const characters = (text: string) => [...text].length
export const utf8Bytes = (text: string) => new TextEncoder().encode(text).length

/** Each part's problem in words (absent when it is fine), and the size of the text agents would receive. */
export function validateSkillForm(form: SkillForm): { errors: Partial<Record<SkillPartKey, string>>; bytes: number; tooLarge: boolean } {
  const document = documentFromForm(form)
  const errors: Partial<Record<SkillPartKey, string>> = {}
  for (const part of skillParts) {
    const value = document[part.key]
    if (part.list) {
      const items = value as string[]
      if (part.required && items.length === 0) errors[part.key] = `${part.label} needs at least one line.`
      else if (items.length > SKILL_LIST_MAX_ITEMS) errors[part.key] = `${part.label} can have at most ${SKILL_LIST_MAX_ITEMS} lines.`
      else if (items.some(item => characters(item) > part.max)) errors[part.key] = `Each line of ${part.label.toLowerCase()} can have at most ${part.max.toLocaleString()} characters.`
      else if (items.some(item => item.includes('\0'))) errors[part.key] = `${part.label} contains a character that cannot be saved.`
    } else {
      const text = value as string
      if (part.required && text.length === 0) errors[part.key] = `${part.label} is required.`
      else if (characters(text) > part.max) errors[part.key] = `${part.label} can have at most ${part.max.toLocaleString()} characters.`
      else if (part.key !== 'useWhen' && /[\r\n]/.test(text)) errors[part.key] = `${part.label} is one line.`
      else if (text.includes('\0')) errors[part.key] = `${part.label} contains a character that cannot be saved.`
    }
  }
  const bytes = utf8Bytes(renderSkillBody(document))
  return { errors, bytes, tooLarge: bytes > SKILL_BODY_MAX_BYTES }
}

/** One skill's measured outcomes (GET /api/skills/outcomes). */
export interface SkillOutcome {
  id: string
  verdict: 'keep' | 'not_helpful' | null
  uses: number; clean: number; learnable: number; ignored: number; corrected: number
  missed: number; recurrences: number; pendingRecurrences: number; pitfallHits: number
  benefit: { with: SkillProcedureStats; without: SkillProcedureStats }
}
export interface SkillProcedureStats { runs: number; toolCalls: number | null; errors: number | null }
export interface SkillOutcomeReport {
  days: number
  missesByCause: Record<string, number>
  usesByTrigger: Record<string, number>
  usesByTriage: Record<string, number>
  lifecycle: Record<string, number>
  recurrences: Record<string, number>
  usageReviews: Record<string, number>
  providerCallsAdded: number
}
export interface SkillOutcomes { skills: Map<string, SkillOutcome>; report: SkillOutcomeReport }

function counts(value: unknown): value is Record<string, number> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    && Object.values(value).every(item => typeof item === 'number' && Number.isInteger(item) && item >= 0)
}
function stats(value: unknown): value is SkillProcedureStats {
  if (typeof value !== 'object' || value === null) return false
  const item = value as Record<string, unknown>
  const average = (field: unknown) => field === null || typeof field === 'number' && field >= 0
  return typeof item.runs === 'number' && average(item.toolCalls) && average(item.errors)
}

export function decodeSkillOutcomes(value: unknown): SkillOutcomes {
  const fail = () => { throw new Error('Invalid Skill Library outcomes.') }
  if (typeof value !== 'object' || value === null) fail()
  const root = value as { skills?: unknown; report?: unknown }
  if (!Array.isArray(root.skills) || typeof root.report !== 'object' || root.report === null) fail()
  const skills = new Map<string, SkillOutcome>()
  for (const raw of root.skills as unknown[]) {
    const item = raw as Record<string, unknown>
    const numbers = ['uses', 'clean', 'learnable', 'ignored', 'corrected', 'missed', 'recurrences', 'pendingRecurrences', 'pitfallHits']
    const benefit = item?.benefit as Record<string, unknown> | undefined
    if (typeof item?.id !== 'string' || !(item.verdict === null || item.verdict === 'keep' || item.verdict === 'not_helpful')
      || numbers.some(name => typeof item[name] !== 'number') || !benefit || !stats(benefit.with) || !stats(benefit.without)) fail()
    skills.set(item.id as string, item as unknown as SkillOutcome)
  }
  const report = root.report as Record<string, unknown>
  for (const name of ['missesByCause', 'usesByTrigger', 'usesByTriage', 'lifecycle', 'recurrences', 'usageReviews'])
    if (!counts(report[name])) fail()
  if (typeof report.days !== 'number' || typeof report.providerCallsAdded !== 'number') fail()
  return { skills, report: report as unknown as SkillOutcomeReport }
}

const causeLabels: Record<string, string> = {
  vocabulary: 'task worded differently', timing: 'delivered too late', mode: 'skill use not Active',
  cap: 'other skills ranked first', not_selected: 'selectable but not sent',
}
const triggerLabels: Record<string, string> = {
  task: 'task match', just_in_time: 'just in time', attached: 'attached', lookup: 'looked up',
}
function listCounts(values: Record<string, number>, labels: Record<string, string>): string {
  const entries = Object.entries(values).filter(([, count]) => count > 0)
  return entries.length === 0 ? 'none' : entries.map(([key, count]) => `${count} ${labels[key] ?? key.replaceAll('_', ' ')}`).join(', ')
}

/** The one-line outcome of a skill in its row, or null when nothing was measured yet. */
export function describeSkillOutcome(outcome: SkillOutcome | undefined): string | null {
  if (!outcome) return null
  const parts: string[] = []
  if (outcome.uses > 0) {
    const followed = outcome.uses - outcome.ignored
    parts.push(`used ${outcome.uses} time${outcome.uses === 1 ? '' : 's'}: followed ${followed}, corrected after ${outcome.corrected}`)
  }
  if (outcome.missed > 0) parts.push(`missed ${outcome.missed} time${outcome.missed === 1 ? '' : 's'}`)
  if (outcome.recurrences > 0) parts.push(`recurred ${outcome.recurrences} time${outcome.recurrences === 1 ? '' : 's'}`)
  else if (outcome.pendingRecurrences > 0) parts.push(`${outcome.pendingRecurrences} possible recurrence${outcome.pendingRecurrences === 1 ? '' : 's'} to confirm`)
  const { with: used, without } = outcome.benefit
  if (used.runs > 0 && without.runs > 0 && used.toolCalls !== null && without.toolCalls !== null)
    parts.push(`with it ${used.toolCalls} calls and ${used.errors ?? 0} errors per use, without it ${without.toolCalls} and ${without.errors ?? 0}`)
  return parts.length === 0 ? null : parts.join(' · ')
}

/** The library's outcome report in plain sentences. */
export function describeSkillReport(report: SkillOutcomeReport): string[] {
  return [
    `Last ${report.days} days. Deliveries: ${listCounts(report.usesByTrigger, triggerLabels)}.`,
    `Outcomes: ${listCounts(report.usesByTriage, { clean: 'clean', learnable: 'to review', ignored: 'not followed', pending: 'not yet evaluated' })}.`,
    `Missed opportunities: ${listCounts(report.missesByCause, causeLabels)}.`,
    `Recurrences: ${listCounts(report.recurrences, { deterministic: 'confirmed by match', model: 'confirmed by review', pending: 'to confirm' })}; changes: ${listCounts(report.lifecycle, { promoted: 'activated', demoted: 'back to Learning', duplicate: 'possible duplicates', merged: 'retired as duplicates', distinct: 'judged distinct', aliases: 'alias additions', verdict: 'verdicts' })}.`,
    `Model calls added by this tracking: ${report.providerCallsAdded}.`,
  ]
}
