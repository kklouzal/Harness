// A voice binding's recent activity (GET /api/channel-bindings/{id}/voice/activity): what became of each thing said in
// the room and of each reply, so "why didn't it respond?" has an answer on the binding page. No transcript text.

export type VoiceActivity = {
  id: string
  kind: 'utterance' | 'agent_speech'
  at: string
  endedAt: string | null
  /** The speaker's visible name or the owner's label for them; null when neither is known (never an ID). */
  speaker: string | null
  outcome: string
  reason: string | null
  transcriptionMs: number | null
  quietWaitMs: number | null
  synthesisMs: number | null
}

const text = (value: unknown, maximum: number): value is string => typeof value === 'string' && value.length > 0 && value.length <= maximum
const optionalText = (value: unknown, maximum: number): value is string | null => value === null || text(value, maximum)
const optionalCount = (value: unknown): value is number | null => value === null || typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const time = (value: unknown): value is string => text(value, 100) && !Number.isNaN(Date.parse(value))

export function decodeVoiceActivity(value: unknown): { activity: VoiceActivity[]; retentionDays: number } {
  const body = typeof value === 'object' && value !== null ? value as Record<string, unknown> : null
  if (!body || !Array.isArray(body.activity) || body.activity.length > 200 || typeof body.retentionDays !== 'number'
      || !Number.isSafeInteger(body.retentionDays) || body.retentionDays < 1)
    throw new Error('Voice activity is invalid.')
  return { retentionDays: body.retentionDays, activity: body.activity.map((entry): VoiceActivity => {
    const item = entry as Record<string, unknown> | null
    if (!item || !text(item.id, 100) || (item.kind !== 'utterance' && item.kind !== 'agent_speech') || !time(item.at)
        || !(item.endedAt === null || time(item.endedAt)) || !optionalText(item.speaker, 500) || !text(item.outcome, 100)
        || !optionalText(item.reason, 100) || !optionalCount(item.transcriptionMs) || !optionalCount(item.quietWaitMs)
        || !optionalCount(item.synthesisMs))
      throw new Error('Voice activity is invalid.')
    return { id: item.id, kind: item.kind, at: item.at, endedAt: item.endedAt, speaker: item.speaker, outcome: item.outcome,
      reason: item.reason, transcriptionMs: item.transcriptionMs, quietWaitMs: item.quietWaitMs, synthesisMs: item.synthesisMs }
  }) }
}

const words = (code: string) => code.replaceAll('_', ' ')
const seconds = (milliseconds: number) => `${(milliseconds / 1000).toFixed(1)} s`

const notSpoken: Record<string, string> = {
  synthesis_failed: 'text-to-speech failed',
  not_media_ready: 'the bot could not speak in the room',
  binding_inactive: 'the binding was disabled or changed',
  settled_elsewhere: 'the reply was already settled',
}

/** What happened, in a sentence: who was heard and what became of it, or what became of a reply. */
export function voiceActivitySummary(entry: VoiceActivity, agentName: string): string {
  if (entry.kind === 'agent_speech') {
    switch (entry.outcome) {
      case 'spoken': return `${agentName} answered aloud${entry.quietWaitMs !== null && entry.quietWaitMs >= 1000 ? ` after waiting ${seconds(entry.quietWaitMs)} for the room to fall quiet` : ''}`
      case 'stopped': return `${agentName}’s reply was stopped by the stop word`
      case 'not_spoken': return `${agentName}’s reply was not spoken: ${notSpoken[entry.reason ?? ''] ?? words(entry.reason ?? 'unknown reason')}`
      case 'interrupted': return `${agentName}’s reply was cut off: ${notSpoken[entry.reason ?? ''] ?? words(entry.reason ?? 'unknown reason')}`
      case 'speech_failed': return `${agentName}’s reply could not be spoken`
      default: return `${agentName}’s reply: ${words(entry.reason ?? entry.outcome)}`
    }
  }
  const who = entry.speaker ?? 'Someone'
  switch (entry.outcome) {
    case 'answered': return `${who} was heard and ${agentName} took it as a turn`
    case 'name_not_said': return `${who} was heard, but did not say “${agentName}”`
    case 'not_allowed': return `${who} was heard, but is not an allowed speaker`
    case 'stop_word': return `${who} said the stop word`
    case 'no_speech': return `${who} made a sound with no recognisable speech`
    case 'transcription_failed': return `${who} spoke, but speech-to-text failed`
    case 'waiting': return `${who} was heard; the turn is waiting`
    case 'sent': return `${who} was heard`
    case 'not_answered': return `${who} was heard, but not answered (${words(entry.reason ?? 'unknown reason')})`
    case 'dropped': return `${who} spoke, but it was dropped (${words(entry.reason ?? 'unknown reason')})`
    default: return `${who}: ${words(entry.reason ?? entry.outcome)}`
  }
}

/** Whether the entry is one where the bot stayed silent although someone may have expected an answer. */
export const voiceActivityNeedsAttention = (entry: VoiceActivity): boolean =>
  ['transcription_failed', 'not_spoken', 'interrupted', 'speech_failed', 'dropped'].includes(entry.outcome)
