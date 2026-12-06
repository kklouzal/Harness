import { hasServerText, isRecord, isUuid } from './jsonValues.ts'
import type { BindingSummarize } from './activeMemory.ts'

export const VOICE_END_SILENCE_MIN_MS = 500
export const VOICE_END_SILENCE_MAX_MS = 5000
export const VOICE_END_SILENCE_STEP_MS = 100
export const VOICE_END_SILENCE_DEFAULT_MS = 2000

export type VoiceDevice = {
  id: string
  revision: string
  name: string
  host: string
  port: number
  agentId: string
  conversationId: string
  enabled: boolean
  continuousListening: boolean
  requireAgentName: boolean
  endSilenceMs: number
  disabledTools: string[]
  activeMemory: boolean
  activeMemorySummarize: BindingSummarize
  stopPhrases: string[]
  hasEncryptionKey: boolean
  status: string
  lastError: string | null
}

const isText = (value: unknown): value is string => typeof value === 'string' && hasServerText(value)
const isTextList = (value: unknown): value is string[] => Array.isArray(value) && value.every(isText)

export function isVoiceEndSilenceMs(value: unknown): value is number {
  return typeof value === 'number' && value >= VOICE_END_SILENCE_MIN_MS && value <= VOICE_END_SILENCE_MAX_MS
    && value % VOICE_END_SILENCE_STEP_MS === 0
}

export type VoiceConversation = { id: string; title: string }

export function decodeVoiceConversations(value: unknown): VoiceConversation[] {
  if (!Array.isArray(value)) throw new Error('Voice conversation list is invalid.')
  const seen = new Set<string>()
  return value.map((row: unknown) => {
    if (!isRecord(row) || !isUuid(row.id) || !isText(row.title) || seen.has(row.id))
      throw new Error('Voice conversation list is invalid.')
    seen.add(row.id)
    return { id: row.id, title: row.title }
  })
}

export function decodeVoiceDevice(value: unknown): VoiceDevice {
  if (!isRecord(value) || !isUuid(value.id) || !isUuid(value.revision) || !isText(value.name) || !isText(value.host)
      || typeof value.port !== 'number' || !Number.isInteger(value.port) || value.port < 1 || value.port > 65535
      || !isUuid(value.agentId) || !isUuid(value.conversationId) || typeof value.enabled !== 'boolean'
      || (value.continuousListening !== undefined && typeof value.continuousListening !== 'boolean')
      || (value.requireAgentName !== undefined && typeof value.requireAgentName !== 'boolean')
      || (value.requireAgentName === true && value.continuousListening !== true)
      || (value.endSilenceMs !== undefined && !isVoiceEndSilenceMs(value.endSilenceMs))
      || !isTextList(value.disabledTools) || typeof value.activeMemory !== 'boolean'
      || (value.activeMemorySummarize !== 'agent' && value.activeMemorySummarize !== 'on' && value.activeMemorySummarize !== 'off')
      || !isTextList(value.stopPhrases) || typeof value.hasEncryptionKey !== 'boolean' || !isText(value.status)
      || (value.lastError !== null && value.lastError !== undefined && typeof value.lastError !== 'string')) {
    throw new Error('Voice satellite data is invalid.')
  }
  return {
    id: value.id, revision: value.revision, name: value.name, host: value.host, port: value.port, agentId: value.agentId,
    conversationId: value.conversationId, enabled: value.enabled,
    continuousListening: value.continuousListening ?? false, requireAgentName: value.requireAgentName ?? false,
    endSilenceMs: value.endSilenceMs ?? VOICE_END_SILENCE_DEFAULT_MS, disabledTools: value.disabledTools,
    activeMemory: value.activeMemory, activeMemorySummarize: value.activeMemorySummarize,
    stopPhrases: value.stopPhrases, hasEncryptionKey: value.hasEncryptionKey, status: value.status,
    lastError: value.lastError ?? null,
  }
}

export function decodeVoiceDevices(value: unknown): VoiceDevice[] {
  if (!isRecord(value) || !Array.isArray(value.devices)) throw new Error('Voice satellite list is invalid.')
  const devices = value.devices.map(decodeVoiceDevice)
  if (new Set(devices.map(device => device.id)).size !== devices.length) throw new Error('Voice satellite list contains duplicate entries.')
  return devices
}

export function voiceDeviceStatus(device: VoiceDevice): { label: string; tone: 'reachable' | 'checking' | 'unavailable' | 'neutral' } {
  if (!device.enabled) return { label: 'Disabled', tone: 'neutral' }
  switch (device.status) {
    case 'listening': return { label: 'Listening', tone: 'reachable' }
    case 'ready': return { label: 'Ready', tone: 'reachable' }
    case 'connecting': return { label: 'Connecting', tone: 'checking' }
    case 'offline': return { label: 'Offline', tone: 'unavailable' }
    case 'error': return { label: 'Error', tone: 'unavailable' }
    case 'unavailable': return { label: 'Unavailable', tone: 'unavailable' }
    default: return { label: 'Status unknown', tone: 'neutral' }
  }
}
