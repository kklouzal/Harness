import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeVoiceActivity, voiceActivityNeedsAttention, voiceActivitySummary, voicePauseSummary, type VoiceActivity } from './bindingVoiceActivity.ts'

const row = (overrides: Partial<VoiceActivity> = {}): VoiceActivity => ({ id: 'a', kind: 'utterance', at: '2026-11-11T10:00:00Z', endedAt: null,
  speaker: 'Kyle', outcome: 'answered', reason: null, transcriptionMs: 400, quietWaitMs: null, synthesisMs: null,
  parts: null, longestPauseMs: null, audiblePauses: null, ...overrides })
const pauses = { spokenInParts: 3, withAudiblePause: 1, audibleMs: 300 }

test('voice activity decodes and refuses unknown shapes', () => {
  assert.deepEqual(decodeVoiceActivity({ activity: [row()], limit: 40, retentionDays: 30, pauses }), { activity: [row()], retentionDays: 30, pauses })
  for (const invalid of [null, { activity: [], pauses }, { activity: [row({ kind: 'other' as never })], retentionDays: 30, pauses },
    { activity: [row({ at: 'never' })], retentionDays: 30, pauses }, { activity: [row({ speaker: '' })], retentionDays: 30, pauses },
    { activity: [row({ parts: -1 })], retentionDays: 30, pauses }, { activity: [], retentionDays: 30 },
    { activity: [], retentionDays: 30, pauses: { ...pauses, withAudiblePause: 4 } }])
    assert.throws(() => decodeVoiceActivity(invalid), /invalid/)
})

test('each outcome reads as why the bot did or did not respond, without IDs', () => {
  const say = (overrides: Partial<VoiceActivity>) => voiceActivitySummary(row(overrides), 'Claudia')
  assert.equal(say({}), 'Kyle was heard and Claudia took it as a turn')
  assert.equal(say({ outcome: 'name_not_said' }), 'Kyle was heard, but did not say “Claudia”')
  assert.equal(say({ outcome: 'name_not_said', reason: 'name_mentioned' }), 'Kyle was heard saying “Claudia”, but not calling Claudia')
  assert.equal(say({ outcome: 'not_allowed', speaker: null }), 'Someone was heard, but is not an allowed speaker')
  assert.equal(say({ outcome: 'stop_word' }), 'Kyle said the stop word')
  assert.equal(say({ outcome: 'no_speech' }), 'Kyle made a sound with no recognisable speech')
  assert.equal(say({ outcome: 'transcription_failed' }), 'Kyle spoke, but speech-to-text failed')
  assert.equal(say({ outcome: 'dropped', reason: 'admission_full' }), 'Kyle spoke, but it was dropped (admission full)')
  assert.equal(say({ kind: 'agent_speech', outcome: 'spoken', quietWaitMs: 1400 }), 'Claudia answered aloud after waiting 1.4 s for the room to fall quiet')
  assert.equal(say({ kind: 'agent_speech', outcome: 'spoken', quietWaitMs: 200 }), 'Claudia answered aloud')
  assert.equal(say({ kind: 'agent_speech', outcome: 'spoken', parts: 4, longestPauseMs: 310, audiblePauses: 1 }),
    'Claudia answered aloud, spoken in 4 parts, longest pause 0.3 s')
  assert.equal(say({ kind: 'agent_speech', outcome: 'spoken', parts: 1, longestPauseMs: 0, audiblePauses: 0 }), 'Claudia answered aloud')
  assert.equal(say({ kind: 'agent_speech', outcome: 'not_spoken', reason: 'synthesis_failed' }), 'Claudia’s reply was not spoken: text-to-speech failed')
  assert.equal(say({ kind: 'agent_speech', outcome: 'stopped' }), 'Claudia’s reply was stopped by the stop word')
  assert.equal(voiceActivityNeedsAttention(row({ outcome: 'transcription_failed' })), true)
  assert.equal(voiceActivityNeedsAttention(row({ outcome: 'name_not_said' })), false)
})

test('the pause summary counts replies spoken in parts, and says nothing before there are any', () => {
  assert.equal(voicePauseSummary(pauses, 30),
    '1 of 3 replies spoken in parts in the last 30 days had an audible pause (more than 0.3 s of silence between two parts)')
  assert.equal(voicePauseSummary({ spokenInParts: 1, withAudiblePause: 0, audibleMs: 300 }, 30),
    '0 of 1 reply spoken in parts in the last 30 days had an audible pause (more than 0.3 s of silence between two parts)')
  assert.equal(voicePauseSummary({ spokenInParts: 0, withAudiblePause: 0, audibleMs: 300 }, 30), null)
})
