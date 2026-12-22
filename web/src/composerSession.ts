import { isSkillChip, isSkillChips } from './skillChips.ts'
import { decodeTurnEdit, TURN_EDIT_KEY, type TurnEdit } from './turnEdit.ts'
import { isQueueVersion } from './serverQueue.ts'
import { MAX_UPLOAD_FILES } from './attachmentUploads.ts'
import { isRecord } from './jsonValues.ts'
import type { SkillChip } from './appTypes.ts'
import { restoreEditingQueuedTurn, type QueuedTurn } from './composerQueue.ts'

// Keep the deployed key stable; payload versions migrate in decodeComposerSession.
export const COMPOSER_SESSION_KEY = 'harness.composer-session.v1'
export const AMBIGUOUS_DISPATCH_ERROR = 'Delivery status is unknown after reload. Inspect conversation history before retrying.'
export const AMBIGUOUS_EDIT_ERROR = 'More than one queued edit was recovered. Review this item before retrying it.'
const MAX_CONTENT_LENGTH = 20_000
const MAX_ID_LENGTH = 200
const MAX_TITLE_LENGTH = 200
const MAX_ERROR_LENGTH = 1_000
const phases = new Set<QueuedTurn['phase']>([
  'pending', 'editing', 'dispatching', 'waiting-for-terminal', 'failed',
])

export type ComposerConversationMetadata = { agentId: string; title: string }
export type QueueEdit = { conversationId: string; original: QueuedTurn }
export type ComposerSessionState = {
  /** The edited entry is owned by the server. Never restore it as a local send. */
  serverEdit?: QueueEdit
  sentEdit?: TurnEdit
  drafts: Record<string, string>
  queues: Record<string, QueuedTurn[]>
  conversations: Record<string, ComposerConversationMetadata>
  /** Skills staged in the composer (the pills above the box), per conversation; kept like the draft text. */
  skills?: Record<string, SkillChip[]>
}

type KnownComposerConversation = { id: string; agentId: string; title: string }

const emptyComposerSession = (): ComposerSessionState => ({ drafts: {}, queues: {}, conversations: {} })

function setOwnEntry<T>(record: Record<string, T>, key: string, value: T): void {
  Object.defineProperty(record, key, { value, enumerable: true, configurable: true, writable: true })
}

export function createTurnRequest(turn: Pick<QueuedTurn, 'id' | 'content' | 'attachmentIds' | 'skills' | 'answerToQuestionId' | 'resumeRunId'>): { content: string; requestId: string; attachmentIds?: string[]; skillIds?: string[]; answerToQuestionId?: string; resumeRunId?: string } {
  return {
    content: turn.content,
    requestId: turn.id,
    ...(turn.resumeRunId ? { resumeRunId: turn.resumeRunId } : {}),
    ...(turn.answerToQuestionId ? { answerToQuestionId: turn.answerToQuestionId } : {}),
    ...(turn.attachmentIds?.length ? { attachmentIds: turn.attachmentIds } : {}),
    ...(turn.skills?.length ? { skillIds: turn.skills.map((skill) => skill.id) } : {}),
  }
}

const validKey = (value: unknown): value is string => {
  if (typeof value !== 'string' || value.length === 0 || value.length > MAX_ID_LENGTH) return false
  try {
    encodeURIComponent(value)
    return true
  } catch {
    return false
  }
}

// An empty message can still have selected skills or an editor holding the draft it displaced.
export function hasComposerDraft(state: ComposerSessionState, conversationId: string): boolean {
  return state.serverEdit?.conversationId === conversationId || state.sentEdit?.conversationId === conversationId
    || (state.skills !== undefined && Object.hasOwn(state.skills, conversationId) && (state.skills[conversationId]?.length ?? 0) > 0)
    || Object.hasOwn(state.drafts, conversationId) && Boolean(state.drafts[conversationId]?.trim())
}

export function composerWorkIds(state: ComposerSessionState): Set<string> {
  const ids = new Set([...Object.keys(state.drafts), ...Object.keys(state.queues)])
  if (state.skills) for (const [id, skills] of Object.entries(state.skills)) if (skills.length) ids.add(id)
  if (state.serverEdit) ids.add(state.serverEdit.conversationId)
  if (state.sentEdit) ids.add(state.sentEdit.conversationId)
  return ids
}

export function normalizeComposerSession(
  state: ComposerSessionState,
  knownConversations: KnownComposerConversation[] = [],
): ComposerSessionState {
  const known = new Map(knownConversations.map((conversation) => [conversation.id, conversation]))
  const conversations: Record<string, ComposerConversationMetadata> = {}
  for (const conversationId of composerWorkIds(state)) {
    if (!hasComposerDraft(state, conversationId) && !(Object.hasOwn(state.queues, conversationId)
      && (state.queues[conversationId]?.length ?? 0) > 0)) continue
    const current = known.get(conversationId)
    const metadata = current
      ? { agentId: current.agentId, title: current.title }
      : Object.hasOwn(state.conversations, conversationId) ? state.conversations[conversationId] : undefined
    if (metadata) setOwnEntry(conversations, conversationId, metadata)
  }
  const skills: Record<string, SkillChip[]> = {}
  for (const [conversationId, staged] of Object.entries(state.skills ?? {}))
    if (staged.length > 0) setOwnEntry(skills, conversationId, staged)
  return { drafts: state.drafts, queues: state.queues, conversations, ...(Object.keys(skills).length ? { skills } : {}),
    ...(state.serverEdit ? { serverEdit: state.serverEdit } : {}), ...(state.sentEdit ? { sentEdit: state.sentEdit } : {}) }
}

export function recoverQueueEdit(state: ComposerSessionState): QueueEdit | null {
  if (state.serverEdit) return state.serverEdit
  for (const [conversationId, queue] of Object.entries(state.queues)) {
    const original = queue.find(turn => turn.phase === 'editing')
    if (original) return { conversationId, original: restoreEditingQueuedTurn(original) }
  }
  return null
}

function decodeServerEdit(value: unknown): QueueEdit | undefined {
  if (!isRecord(value) || !validKey(value.conversationId) || !isRecord(value.original)) return
  const row = value.original
  if (!validKey(row.id) || !validKey(row.serverEntryId) || !isQueueVersion(row.queueVersion)
    || typeof row.content !== 'string' || !row.content.length || row.content.length > MAX_CONTENT_LENGTH
    || row.attachmentIds !== undefined && (!Array.isArray(row.attachmentIds) || row.attachmentIds.length > MAX_UPLOAD_FILES
      || !row.attachmentIds.every(validKey))
    || row.skills !== undefined && !isSkillChips(row.skills, 3)) return
  return { conversationId: value.conversationId, original: {
    id: row.id, serverEntryId: row.serverEntryId, queueVersion: row.queueVersion, phase: 'pending', content: row.content,
    ...(row.attachmentIds ? { attachmentIds: row.attachmentIds } : {}), ...(row.skills ? { skills: row.skills } : {}),
  } }
}

export function decodeComposerSession(raw: string | null, legacy?: ComposerSessionStorage): ComposerSessionState {
  if (raw === null) return emptyComposerSession()
  let value: unknown
  try { value = JSON.parse(raw) } catch { return emptyComposerSession() }
  if (!value || typeof value !== 'object' || ![1, 2].includes((value as { version?: number }).version ?? 0)) return emptyComposerSession()
  const record = value as { version: number; drafts?: unknown; queues?: unknown; conversations?: unknown; skills?: unknown; serverEdit?: unknown; sentEdit?: unknown }
  const serverEdit = decodeServerEdit(record.serverEdit)
  const drafts: Record<string, string> = {}
  if (record.drafts && typeof record.drafts === 'object' && !Array.isArray(record.drafts))
    for (const [id, content] of Object.entries(record.drafts)) if (validKey(id) && typeof content === 'string' && content.length <= MAX_CONTENT_LENGTH) setOwnEntry(drafts, id, content)
  const queues: Record<string, QueuedTurn[]> = {}
  let editingTurnRecovered = Boolean(serverEdit)
  if (record.queues && typeof record.queues === 'object' && !Array.isArray(record.queues)) for (const [id, candidate] of Object.entries(record.queues)) {
    if (!validKey(id) || !Array.isArray(candidate)) continue
    const queue: QueuedTurn[] = []
    for (const item of candidate) {
      if (!item || typeof item !== 'object') continue
      const turn = item as Record<string, unknown>
      const attachmentIds = Array.isArray(turn.attachmentIds)
        ? turn.attachmentIds.filter(validKey).slice(0, MAX_UPLOAD_FILES)
        : []
      const skills = Array.isArray(turn.skills) ? turn.skills.filter(isSkillChip).slice(0, 3) : []
      if (!validKey(turn.id) || typeof turn.content !== 'string' || (!turn.content.trim() && attachmentIds.length === 0) || turn.content.length > MAX_CONTENT_LENGTH || !phases.has(turn.phase as QueuedTurn['phase'])) continue
      if (turn.retryAfterRunId !== undefined && turn.retryAfterRunId !== null && !validKey(turn.retryAfterRunId)) continue
      if (turn.steerRunId !== undefined && !validKey(turn.steerRunId)) continue
      if (turn.queueVersion !== undefined && (!isQueueVersion(turn.queueVersion) || !turn.steerRunId
          || (turn.phase !== 'failed' && turn.phase !== 'dispatching'))) continue
      if (turn.resumeRunId !== undefined && !validKey(turn.resumeRunId)) continue
      if (turn.answerToQuestionId !== undefined && !validKey(turn.answerToQuestionId)) continue
      if (turn.waitForInternalWake !== undefined && turn.waitForInternalWake !== true) continue
      if (turn.error !== undefined && typeof turn.error !== 'string') continue
      // A long reason is cut, never a cause to drop the message it is about.
      let phase = turn.phase as QueuedTurn['phase']; let error = turn.error?.slice(0, MAX_ERROR_LENGTH); let retryAfterRunId = turn.retryAfterRunId as string | null | undefined; const steerRunId = turn.steerRunId as string | undefined; const answerToQuestionId = turn.answerToQuestionId as string | undefined
      // A reload interrupted this send. A turn's id is its request ID, and admission replays a request it already
      // admitted (the same turn comes back, nothing is sent twice), so the turn is simply sent again. A steering
      // attempt is not resent blindly: where it went decides what Retry does (ChatWorkspace retryFailedQueuedTurn).
      if (phase === 'dispatching') {
        retryAfterRunId = undefined
        if (steerRunId === undefined) { phase = 'pending'; error = undefined }
        else { phase = 'failed'; error = AMBIGUOUS_DISPATCH_ERROR }
      }
      if (phase === 'editing') {
        if (editingTurnRecovered) {
          phase = 'failed'; error = AMBIGUOUS_EDIT_ERROR; retryAfterRunId = undefined
        } else editingTurnRecovered = true
      }
      queue.push({ id: turn.id, content: turn.content, ...(typeof turn.resumeRunId === 'string' ? { resumeRunId: turn.resumeRunId } : {}), ...(attachmentIds.length ? { attachmentIds } : {}), ...(skills.length ? { skills } : {}), ...(answerToQuestionId !== undefined ? { answerToQuestionId } : {}), phase, ...(retryAfterRunId !== undefined ? { retryAfterRunId } : {}), ...(steerRunId !== undefined ? { steerRunId } : {}), ...(turn.waitForInternalWake === true && (phase === 'editing' || phase === 'waiting-for-terminal') ? { waitForInternalWake: true } : {}), ...(error !== undefined ? { error } : {}),
        ...(turn.queueVersion !== undefined ? { queueVersion: turn.queueVersion } : {}) })
    }
    if (queue.length) setOwnEntry(queues, id, queue)
  }
  const conversations: Record<string, ComposerConversationMetadata> = {}
  if (record.conversations && typeof record.conversations === 'object' && !Array.isArray(record.conversations)) for (const [id, candidate] of Object.entries(record.conversations)) {
    if (!validKey(id) || !candidate || typeof candidate !== 'object') continue
    const metadata = candidate as Record<string, unknown>
    if (validKey(metadata.agentId) && typeof metadata.title === 'string' && metadata.title.trim() && metadata.title.length <= MAX_TITLE_LENGTH)
      setOwnEntry(conversations, id, { agentId: metadata.agentId, title: metadata.title })
  }
  const skills: Record<string, SkillChip[]> = {}
  if (record.skills && typeof record.skills === 'object' && !Array.isArray(record.skills))
    for (const [id, staged] of Object.entries(record.skills))
      if (validKey(id) && Array.isArray(staged)) setOwnEntry(skills, id, staged.filter(isSkillChip).slice(0, 3))
  let sentEdit = record.sentEdit
  if (legacy && record.version === 2 && !('sentEdit' in record) && !editingTurnRecovered) {
    const previous = legacy.getItem(TURN_EDIT_KEY)
    if (previous) {
      try { sentEdit = JSON.parse(previous) } catch { sentEdit = null }
    }
  }
  const edit = editingTurnRecovered ? null : decodeTurnEdit(sentEdit)
  return normalizeComposerSession({ drafts, queues, conversations, skills,
    ...(serverEdit ? { serverEdit } : {}), ...(edit ? { sentEdit: edit } : {}) })
}

type ComposerSessionStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>

export function recoverComposerSession(storage: ComposerSessionStorage): ComposerSessionState {
  return decodeComposerSession(storage.getItem(COMPOSER_SESSION_KEY), storage)
}

export function encodeComposerSession(state: ComposerSessionState): string {
  // Explicit null prevents a leftover legacy key from reviving a discarded edit.
  return JSON.stringify({ version: 2, sentEdit: null, ...normalizeComposerSession(state) })
}
