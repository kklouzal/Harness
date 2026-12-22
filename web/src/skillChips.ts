import { ApiError } from './appApi.ts'
import type { SkillChip } from './appTypes.ts'
import { isRecord, isUuid } from './jsonValues.ts'

/** Skills one message may carry (SkillStore.MaximumAttachedSkills on the server). */
export const MAX_ATTACHED_SKILLS = 3

/** A skill chip of a message or queue entry (MessageSkillChip on the server). */
export const isSkillChip = (value: unknown): value is SkillChip => isRecord(value) &&
  isUuid(value.id) && typeof value.title === 'string' && (value.origin === 'user' || value.origin === 'learned') &&
  (value.bytes === undefined || Number.isSafeInteger(value.bytes) && (value.bytes as number) > 0) &&
  (value.attachable === undefined || typeof value.attachable === 'boolean')

/** The room a run has for skills it receives at once (SkillContextSession.MaximumAutomaticBytes). */
export const SKILL_DELIVERY_WINDOW_BYTES = 24 * 1024

/**
 * The staged skills a run would hold back because they do not fit the delivery window, taken in order as the server
 * takes them (a skill that does not fit is held back whole and the next is tried). Skills of unknown size are assumed
 * to fit. The window can also hold skills delivered earlier in the conversation, so this is the least that is held back.
 */
export function heldBackSkills(staged: readonly SkillChip[]): SkillChip[] {
  let room = SKILL_DELIVERY_WINDOW_BYTES
  const held: SkillChip[] = []
  for (const skill of staged) {
    if (skill.bytes === undefined) continue
    if (skill.bytes > room) held.push(skill)
    else room -= skill.bytes
  }
  return held
}

/** The warning for `held`, or null when every staged skill fits. */
export function heldBackWarning(staged: readonly SkillChip[]): string | null {
  const held = heldBackSkills(staged)
  if (held.length === 0) return null
  const total = staged.reduce((sum, skill) => sum + (skill.bytes ?? 0), 0)
  const names = held.map((skill) => `“${skill.title}”`).join(' and ')
  return `Together these skills are ${Math.ceil(total / 1024)} KiB, more than the ${SKILL_DELIVERY_WINDOW_BYTES / 1024} KiB an agent receives at once: ${names} would be held back. Remove one to send them all.`
}
export const isSkillChips = (value: unknown, maximum: number): value is SkillChip[] =>
  Array.isArray(value) && value.length <= maximum && value.every(isSkillChip)

export type SkillPickerOrigin = 'all' | 'user' | 'learned'

/** The picker's list: skills a message can carry (active or shadow), searched by title and summary. */
export function skillPickerPath(query: string, origin: SkillPickerOrigin, after: string | null = null): string {
  const parameters = new URLSearchParams({ attachable: 'true' })
  const text = query.trim().slice(0, 160)
  if (text) parameters.set('query', text)
  if (origin !== 'all') parameters.set('origin', origin)
  if (after !== null) {
    if (!isUuid(after)) throw new Error('Invalid skill picker cursor.')
    parameters.set('after', after)
  }
  return `/api/skills?${parameters.toString()}`
}

/** The staged skills with `skill` added: once, and never past the limit. */
export function withSkill(staged: readonly SkillChip[], skill: SkillChip): SkillChip[] {
  if (staged.some((item) => item.id === skill.id) || staged.length >= MAX_ATTACHED_SKILLS) return [...staged]
  return [...staged, skill]
}

/**
 * The skills Edit and resend offers again for a sent message: those that can still be attached (a retired one cannot),
 * at most three, the first ones it was sent with. Steering delivered to the run can have joined up to nine more to the
 * same message, but a send carries at most three. `note` names what was left out, or is null.
 */
export function editedTurnSkills(skills: readonly SkillChip[] | undefined): { staged: SkillChip[]; note: string | null } {
  const retired = (skills ?? []).filter((skill) => skill.attachable === false)
  const attachable = (skills ?? []).filter((skill) => skill.attachable !== false)
  const staged = attachable.slice(0, MAX_ATTACHED_SKILLS)
  const notes: string[] = []
  if (retired.length > 0)
    notes.push(`${quotedList(retired)} ${retired.length === 1 ? 'was' : 'were'} retired in the Skill Library, so the edited message does not carry ${retired.length === 1 ? 'it' : 'them'}.`)
  const beyond = attachable.slice(MAX_ATTACHED_SKILLS)
  if (beyond.length > 0)
    notes.push(`${quotedList(beyond)} ${beyond.length === 1 ? 'is' : 'are'} left out: a message carries at most ${MAX_ATTACHED_SKILLS} skills.`)
  return { staged, note: notes.length > 0 ? notes.join(' ') : null }
}

const quotedList = (skills: readonly Pick<SkillChip, 'title'>[]) => {
  const names = skills.map((skill) => `“${skill.title}”`)
  return names.length === 1 ? names[0] : `${names.slice(0, -1).join(', ')} and ${names.at(-1)}`
}

/**
 * A `skill_unavailable` refusal in words that name every refused skill: the server names a retired one, and one that
 * no longer exists by the title the message's pill still shows. Null for any other failure (its own message stands).
 */
export function skillRefusalText(reason: unknown, sent: readonly SkillChip[] | undefined): string | null {
  if (!(reason instanceof ApiError) || reason.code !== 'skill_unavailable') return null
  const listed = (reason.details as { unavailableSkills?: unknown } | null)?.unavailableSkills
  if (!Array.isArray(listed) || listed.length === 0) return null
  const named = listed.map((item: unknown) => {
    const record = item as { id?: unknown; title?: unknown }
    const title = typeof record.title === 'string' ? record.title : sent?.find((skill) => skill.id === record.id)?.title
    return title === undefined ? null : { title }
  })
  if (named.some((item) => item === null)) return null
  return `${quotedList(named as { title: string }[])} can no longer be attached (retired or deleted in the Skill Library). Remove ${named.length === 1 ? 'it' : 'them'} and send again.`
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
