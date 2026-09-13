import { isRecord } from './jsonValues.ts'
type SkillMode = 'disabled' | 'shadow' | 'active'

export const SKILL_LIBRARY_PATH = '/api/skills'
export type SkillSummary = {
  id: string; title: string; status: 'active' | 'shadow' | 'retired'; revision: number
  retirementReason: string | null; originAgentId: string | null; originAgentName: string | null
}
export type SkillPage = { skills: SkillSummary[]; hasMore: boolean; nextCursor: string | null }
export type SkillDetail = {
  id: string; revision: number; status: SkillSummary['status']; body: string; validation: string
  originAgentId: string | null; originAgentName: string | null
}
export type MiningStatus = {
  pending: number; completed: number; failed: number; stale: number; calls: number
  promptTokens: number | null; completionTokens: number | null; unknownUsageCalls: number
  lastFailure?: string | null
}
export type SkillLibraryRequest = <T>(path: string, init?: RequestInit) => Promise<T>
const uuid = (v: unknown): v is string => typeof v === 'string' && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(v)
const status = (v: unknown): v is SkillSummary['status'] => v === 'active' || v === 'shadow' || v === 'retired'
const revision = (v: unknown): v is number => Number.isSafeInteger(v) && (v as number) > 0
const nullableText = (v: unknown) => v === null || typeof v === 'string'

export function libraryListPath(after: string | null = null): string {
  if (after !== null && !uuid(after)) throw new Error('Invalid Skill Library page cursor.')
  return SKILL_LIBRARY_PATH + (after ? `?after=${encodeURIComponent(after)}` : '')
}
export function librarySkillPath(id: string, action: 'activate' | 'retire' | null = null): string {
  if (!uuid(id)) throw new Error('Invalid skill identity.')
  return `${SKILL_LIBRARY_PATH}/${encodeURIComponent(id)}${action ? `/${action}` : ''}`
}
export function decodeSkillPage(value: unknown, after: string | null): SkillPage {
  if (!isRecord(value) || !Array.isArray(value.skills) || value.skills.length > 50 || typeof value.hasMore !== 'boolean')
    throw new Error('Invalid Skill Library response.')
  if (after !== null && !uuid(after)) throw new Error('Invalid Skill Library page cursor.')
  // PostgreSQL UUID order agrees with canonical fixed-width lowercase text.
  // Check every row, including a final page: a stale, repeated or reversed page
  // must not silently navigate back to previously visited skills.
  let previous = after?.toLowerCase() ?? null
  for (const item of value.skills) {
    if (!isRecord(item) || !uuid(item.id) || typeof item.title !== 'string' || !status(item.status) ||
        !revision(item.revision) || !nullableText(item.retirementReason) ||
        !(item.originAgentId === null || uuid(item.originAgentId)) || !nullableText(item.originAgentName))
      throw new Error('Invalid Skill Library entry.')
    const canonicalId = item.id.toLowerCase()
    if (previous !== null && canonicalId <= previous)
      throw new Error('Skill Library pagination did not advance.')
    previous = canonicalId
  }
  const last = value.skills.at(-1) as SkillSummary | undefined
  if (value.hasMore ? !last || value.nextCursor !== last.id || value.nextCursor === after : value.nextCursor !== null)
    throw new Error('Skill Library pagination did not advance.')
  return value as SkillPage
}
export function decodeSkillDetail(value: unknown, id: string): SkillDetail {
  if (!isRecord(value) || value.id !== id || !revision(value.revision) || !status(value.status) ||
      typeof value.body !== 'string' || new TextEncoder().encode(value.body).length > 8192 ||
      typeof value.validation !== 'string' || !(value.originAgentId === null || uuid(value.originAgentId)) || !nullableText(value.originAgentName))
    throw new Error('Invalid skill detail response.')
  return value as SkillDetail
}
export function decodeSkillMode(value: unknown): SkillMode {
  if (!isRecord(value) || !['disabled', 'shadow', 'active'].includes(value.mode as string))
    throw new Error('Invalid skill-mode response.')
  return value.mode as SkillMode
}
export function decodeMiningStatus(value: unknown): MiningStatus {
  const count = (n: unknown) => Number.isSafeInteger(n) && (n as number) >= 0
  if (!isRecord(value) || !['pending', 'completed', 'failed', 'stale', 'calls', 'unknownUsageCalls'].every(key => count(value[key])) ||
      !(value.promptTokens === null || count(value.promptTokens)) || !(value.completionTokens === null || count(value.completionTokens)) ||
      !(value.lastFailure === undefined || nullableText(value.lastFailure)))
    throw new Error('Invalid Skill Library mining status.')
  return value as MiningStatus
}
export function canActivateSkill(mode: SkillMode | null, detail: SkillDetail | null): boolean {
  return mode === 'active' && detail?.status === 'shadow'
}

// An empty later page says nothing about the preceding shared library. This is
// also used after a confirmed delete when the attempted refresh fails.
export function emptySkillPageMessage(after: string | null, refreshNeeded = false): string {
  if (refreshNeeded) return 'No skills are shown. Refresh the library to verify the remaining entries.'
  return after === null ? 'No learned skills in your library yet.' :
    'No skills remain on this page. Return to the first page or refresh the library.'
}
