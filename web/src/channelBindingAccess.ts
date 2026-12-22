import { normalizeProfileLabel } from './channelDiscovery.ts'
import { isRecord } from './jsonValues.ts'
import type { ChannelBinding } from './channelManagement.ts'

export type BindingAllowedUser = Pick<ChannelBinding['allowedUsers'][number], 'nativeUserId' | 'displayName' | 'enabled'>
export type BindingVoiceParticipant = {
  nativeUserId: string
  displayName: string | null
  muted: boolean
  deafened: boolean
  serverMuted: boolean
  serverDeafened: boolean
  reconnecting: boolean
}
export type BindingVoiceParticipants = {
  sessionId: string
  scopeId: string
  conversationId: string
  joinedAt: string
  observedAt: string
  participants: BindingVoiceParticipant[]
}

const text = (value: unknown, maximum = 500): value is string =>
  typeof value === 'string' && value.length > 0 && value.length <= maximum
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))

/** Decode only lightweight current participants; no transcript history is requested. */
export function decodeBindingVoiceParticipants(value: unknown, binding: Pick<ChannelBinding, 'nativeScopeId' | 'nativeConversationId'>): BindingVoiceParticipants | null {
  if (!isRecord(value) || !('context' in value)) throw new Error('Voice participant response is invalid.')
  const { context } = value
  if (context === null) return null
  if (!isRecord(context) || !text(context.sessionId, 100) || context.scopeId !== binding.nativeScopeId
      || context.conversationId !== binding.nativeConversationId || !timestamp(context.joinedAt)
      || !timestamp(context.observedAt) || !Array.isArray(context.participants) || context.participants.length > 10_000)
    throw new Error('Voice participants do not match this binding.')
  const ids = new Set<string>()
  const participants = context.participants.map((participant: unknown): BindingVoiceParticipant => {
    if (!isRecord(participant) || !text(participant.nativeUserId) || ids.has(participant.nativeUserId)
        || !(participant.displayName === null || typeof participant.displayName === 'string' && participant.displayName.length <= 500)
        || typeof participant.muted !== 'boolean' || typeof participant.deafened !== 'boolean'
        || typeof participant.serverMuted !== 'boolean' || typeof participant.serverDeafened !== 'boolean'
        || typeof participant.reconnecting !== 'boolean') throw new Error('Voice participant response is invalid.')
    ids.add(participant.nativeUserId)
    return { nativeUserId: participant.nativeUserId, displayName: participant.displayName,
      muted: participant.muted, deafened: participant.deafened, serverMuted: participant.serverMuted,
      serverDeafened: participant.serverDeafened, reconnecting: participant.reconnecting }
  })
  return { sessionId: context.sessionId, scopeId: context.scopeId as string, conversationId: context.conversationId as string,
    joinedAt: context.joinedAt, observedAt: context.observedAt, participants }
}

/** Access changes preserve disabled and outside-room rows; identity is always the native ID. */
export function setBindingUserAccess(users: readonly BindingAllowedUser[], nativeUserId: string, displayName: string | null, enabled: boolean): BindingAllowedUser[] {
  if (!text(nativeUserId) || /[\r\n|]/.test(nativeUserId)) throw new Error('The selected native user ID is invalid.')
  const existing = users.find((user) => user.nativeUserId === nativeUserId)
  if (!existing && !enabled) return users.map(({ nativeUserId, displayName, enabled }) => ({ nativeUserId, displayName, enabled }))
  if (!existing && users.length >= 1_000) throw new Error('No more than 1,000 allowed users may be configured.')
  const next = users.map((user) => ({ nativeUserId: user.nativeUserId, displayName: user.displayName,
    enabled: user.nativeUserId === nativeUserId ? enabled : user.enabled }))
  if (!existing) next.push({ nativeUserId, displayName: normalizeProfileLabel(displayName), enabled })
  return next
}
