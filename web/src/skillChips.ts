import type { SkillChip } from './appTypes.ts'
import { isRecord, isUuid } from './jsonValues.ts'

/** Skills one message may carry (SkillStore.MaximumAttachedSkills on the server). */
export const MAX_ATTACHED_SKILLS = 3

/** A skill chip of a message or queue entry (MessageSkillChip on the server). */
export const isSkillChip = (value: unknown): value is SkillChip => isRecord(value) &&
  isUuid(value.id) && typeof value.title === 'string' && (value.origin === 'user' || value.origin === 'learned')
export const isSkillChips = (value: unknown, maximum: number): value is SkillChip[] =>
  Array.isArray(value) && value.length <= maximum && value.every(isSkillChip)

export type SkillPickerOrigin = 'all' | 'user' | 'learned'

/** The picker's list: skills a message can carry (active or shadow), searched by title and summary. */
export function skillPickerPath(query: string, origin: SkillPickerOrigin): string {
  const parameters = new URLSearchParams({ attachable: 'true' })
  const text = query.trim().slice(0, 160)
  if (text) parameters.set('query', text)
  if (origin !== 'all') parameters.set('origin', origin)
  return `/api/skills?${parameters.toString()}`
}

/** The staged skills with `skill` added: once, and never past the limit. */
export function withSkill(staged: readonly SkillChip[], skill: SkillChip): SkillChip[] {
  if (staged.some((item) => item.id === skill.id) || staged.length >= MAX_ATTACHED_SKILLS) return [...staged]
  return [...staged, skill]
}

/** Why a listed skill cannot be chosen now, or null when it can. */
export function skillPickerUnavailable(staged: readonly SkillChip[], id: string): string | null {
  if (staged.some((item) => item.id === id)) return 'Already attached'
  if (staged.length >= MAX_ATTACHED_SKILLS) return `A message can carry at most ${MAX_ATTACHED_SKILLS} skills`
  return null
}

/** The option the arrow keys move to, wrapping at both ends; -1 when the list is empty. */
export function movePickerIndex(current: number, delta: number, length: number): number {
  if (length === 0) return -1
  if (current < 0) return delta > 0 ? 0 : length - 1
  return (current + delta + length) % length
}

export const skillChipLabel = (skill: Pick<SkillChip, 'title'>) => `Skill: ${skill.title}`
export const skillOriginLabel = (skill: Pick<SkillChip, 'origin'>) => skill.origin === 'user' ? 'Mine' : 'Learned'
