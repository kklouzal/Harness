import { isRecord, isUuid } from './jsonValues.ts'
type SkillMode = 'disabled' | 'shadow' | 'active'

export const SKILL_LIBRARY_PATH = '/api/skills'
export const SKILL_QUERY_MAX_LENGTH = 160
export type SkillStatus = 'active' | 'shadow' | 'retired'
/** `summary` and the three times are absent from a server older than this page; absent stays unknown. */
export type SkillSummary = {
  id: string; title: string; status: SkillStatus; revision: number
  retirementReason: string | null; originAgentId: string | null; originAgentName: string | null
  summary?: string; lastUsedAt?: string | null; revisedAt?: string; expiresAt?: string
}
export type SkillCounts = Record<SkillStatus, number>
export type SkillPage = { skills: SkillSummary[]; hasMore: boolean; nextCursor: string | null; counts?: SkillCounts }
export type SkillDocument = {
  title: string; summary: string; useWhen: string
  requires: string[]; procedure: string[]; avoid: string[]; verify: string[]; capabilityRequirements: string[]
}
export type SkillDetail = {
  id: string; revision: number; status: SkillStatus; body: string; validation: string
  originAgentId: string | null; originAgentName: string | null
  document?: SkillDocument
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
const textList = (v: unknown): v is string[] => Array.isArray(v) && v.length <= 24 && v.every(item => typeof item === 'string')

export const noSkillFilter: SkillFilter = { status: null, query: '' }

export function libraryListPath(after: string | null = null, filter: SkillFilter = noSkillFilter): string {
  if (after !== null && !isUuid(after)) throw new Error('Invalid Skill Library page cursor.')
  const query = filter.query.trim()
  if (query.length > SKILL_QUERY_MAX_LENGTH) throw new Error('Skill Library search text is too long.')
  const parameters = new URLSearchParams()
  if (after) parameters.set('after', after)
  if (filter.status) parameters.set('status', filter.status)
  if (query) parameters.set('query', query)
  const search = parameters.toString()
  return SKILL_LIBRARY_PATH + (search ? `?${search}` : '')
}
export function librarySkillPath(id: string, action: 'activate' | 'retire' | null = null): string {
  if (!isUuid(id)) throw new Error('Invalid skill identity.')
  return `${SKILL_LIBRARY_PATH}/${encodeURIComponent(id)}${action ? `/${action}` : ''}`
}
export function decodeSkillPage(value: unknown, after: string | null): SkillPage {
  if (!isRecord(value) || !Array.isArray(value.skills) || value.skills.length > 50 || typeof value.hasMore !== 'boolean')
    throw new Error('Invalid Skill Library response.')
  if (after !== null && !isUuid(after)) throw new Error('Invalid Skill Library page cursor.')
  if (value.counts !== undefined && (!isRecord(value.counts) || !(['active', 'shadow', 'retired'] as const).every(key => count((value.counts as Record<string, unknown>)[key]))))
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
        !(item.revisedAt === undefined || time(item.revisedAt)) || !(item.expiresAt === undefined || time(item.expiresAt)))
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
      typeof value.body !== 'string' || new TextEncoder().encode(value.body).length > 8192 ||
      typeof value.validation !== 'string' || !(value.originAgentId === null || isUuid(value.originAgentId)) || !nullableText(value.originAgentName))
    throw new Error('Invalid skill detail response.')
  decodeSkillDocument(value.document)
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

export const skillStatusLabels: Record<SkillStatus, string> = { active: 'Active', shadow: 'Shadow', retired: 'Retired' }

/** What a status means for the agents right now: an active skill is supplied only in Active mode. */
export function skillStatusMeaning(skillStatus: SkillStatus, mode: SkillMode | null): string {
  if (skillStatus === 'retired') return 'Agents no longer receive this skill.'
  if (skillStatus === 'shadow') return 'Learned but not given to agents until you activate it.'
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
export function emptySkillPageMessage(after: string | null, refreshNeeded = false, filtered = false): string {
  if (refreshNeeded) return 'No skills are shown. Refresh the library to verify the remaining entries.'
  if (after !== null) return 'No skills remain on this page. Return to the first page or refresh the library.'
  return filtered ? 'No skills match this search or filter.' : 'No learned skills in your library yet.'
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
  if (skill.expiresAt === undefined) return null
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
