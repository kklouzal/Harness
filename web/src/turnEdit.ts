import type { Message, SkillChip } from './appTypes.ts'
import { isSkillChips } from './skillChips.ts'
import { compareText, compareTimestamps } from './timestampOrder.ts'

// Edit and resend (POST /api/conversations/{id}/edit-turn): the conversation returns to just
// before one of its user turns, which is hidden with everything after it, and the edited text
// is admitted as the new turn in the same request. Coding conversations also restore their
// files to how they were when that turn started.

/** One user message being edited in the composer. */
export type TurnEdit = {
  conversationId: string
  runId: string
  messageId: string
  createdAt: string
  /** Visible user turns the edit hides: the edited one and every later one. */
  hiddenTurns: number
  attachments: number
  /** The draft the edit replaced, restored when it is cancelled. */
  previousDraft: string
  previousSkills?: SkillChip[]
  /** One idempotency key per edit, so a retried send cannot admit twice. */
  requestId: string
  /** Whether the conversation codes in a project (files are restored); null while unknown. */
  coding: boolean | null
}

/** A turn's own (first) user message that no rewind has hidden. One that the agent got while it worked is part of its turn. */
export const isEditableTurnMessage = (message: Message): message is Message & { runId: string } =>
  message.role === 'user' && message.runId !== null && message.runSequence === 0 && !message.delivered && message.rewound !== true

export function beginTurnEdit(message: Message & { runId: string }, messages: readonly Message[], previousDraft: string,
  requestId: string, coding: boolean | null): TurnEdit {
  // Server timestamps trim fractional zeros, so their text does not sort chronologically.
  const hiddenTurns = messages.filter((candidate) => isEditableTurnMessage(candidate)
    && (candidate.id === message.id
      || (compareTimestamps(candidate.createdAt, message.createdAt) || compareText(candidate.id, message.id)) > 0)).length
  return {
    conversationId: message.conversationId, runId: message.runId, messageId: message.id, createdAt: message.createdAt,
    hiddenTurns: Math.max(1, hiddenTurns), attachments: message.attachments?.length ?? 0, previousDraft, requestId, coding,
  }
}

export const turnEditPath = (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/edit-turn`

/** `skillIds`: the skills the edited message carries (the composer offers the original message's again). */
export const turnEditRequest = (edit: TurnEdit, content: string, skillIds: readonly string[] = []) =>
  ({ runId: edit.runId, content, requestId: edit.requestId, ...(skillIds.length ? { skillIds: [...skillIds] } : {}) })

/** What sending the edit does, shown while editing (the composer's confirmation). */
export function turnEditNotice(edit: TurnEdit, also: { heldMessages?: number; replacesRewind?: number | null } = {}): string {
  const later = edit.hiddenTurns - 1
  const hidden = later === 0
    ? 'Sending hides this message and the reply to it'
    : `Sending hides this message, its reply and the ${later} later turn${later === 1 ? '' : 's'}`
  const files = edit.coding === true
    ? ' This project\'s files are restored to how they were before this message.'
    : edit.coding === null ? ' In a coding conversation the files are also restored to how they were before it.' : ''
  const attachments = edit.attachments > 0
    ? ` Its ${edit.attachments} attached file${edit.attachments === 1 ? ' is' : 's are'} not sent again.`
    : ''
  // A held queue follows the person's next turn, which the edited message is.
  const held = also.heldMessages
    ? ` The ${also.heldMessages === 1 ? 'queued message is' : `${also.heldMessages} queued messages are`} sent after it.` : ''
  // The newest rewind is the one in effect: files and transcript go to just before this message instead.
  const rewind = also.replacesRewind != null ? ` This replaces the pending rewind to checkpoint #${also.replacesRewind}.` : ''
  return `${hidden} (they stay collapsed in the transcript), then sends the edited text as a new turn.${files}${attachments}${held}${rewind}`
}

// Before the composer stored edit identity and text in the same write, the
// edit lived in this separate account-scoped session key. Read for migration only.
export const TURN_EDIT_KEY = 'harness.turn-edit.v1'

const MAX_ID_LENGTH = 200, MAX_DRAFT_LENGTH = 20_000

export function decodeTurnEdit(value: unknown): TurnEdit | null {
  if (typeof value !== 'object' || value === null) return null
  const edit = value as Record<string, unknown>
  const id = (candidate: unknown): candidate is string => typeof candidate === 'string' && candidate.length > 0 && candidate.length <= MAX_ID_LENGTH
  const count = (candidate: unknown): candidate is number => typeof candidate === 'number' && Number.isSafeInteger(candidate) && candidate >= 0
  if (!id(edit.conversationId) || !id(edit.runId) || !id(edit.messageId) || !id(edit.requestId)
      || typeof edit.createdAt !== 'string' || Number.isNaN(Date.parse(edit.createdAt))
      || !count(edit.hiddenTurns) || edit.hiddenTurns < 1 || !count(edit.attachments)
      || typeof edit.previousDraft !== 'string' || edit.previousDraft.length > MAX_DRAFT_LENGTH
      || edit.previousSkills !== undefined && !isSkillChips(edit.previousSkills, 3)
      || !(edit.coding === null || typeof edit.coding === 'boolean')) return null
  return {
    conversationId: edit.conversationId, runId: edit.runId, messageId: edit.messageId, createdAt: edit.createdAt,
    hiddenTurns: edit.hiddenTurns, attachments: edit.attachments, previousDraft: edit.previousDraft, requestId: edit.requestId,
    coding: edit.coding,
    ...(edit.previousSkills ? { previousSkills: edit.previousSkills } : {}),
  }
}
