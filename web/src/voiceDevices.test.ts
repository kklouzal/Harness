import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeVoiceDevice, voiceDeviceStatus } from './voiceDevices.ts'

const device = {
  id: '00000000-0000-4000-8000-000000000001',
  revision: '00000000-0000-4000-8000-000000000002',
  name: 'Echo',
  host: '192.168.1.50',
  port: 6053,
  agentId: '00000000-0000-4000-8000-000000000003',
  conversationId: '00000000-0000-4000-8000-000000000004',
  enabled: true,
  disabledTools: [],
  activeMemory: false,
  activeMemorySummarize: 'agent',
  stopPhrases: ['stop'],
  hasEncryptionKey: true,
  status: 'ready',
  lastError: null,
}

test('voice devices without listening options keep local wake', () => {
  const decoded = decodeVoiceDevice(device)
  assert.equal(decoded.continuousListening, false)
  assert.equal(decoded.requireAgentName, false)
  assert.equal(decoded.endSilenceMs, 2000)
  assert.equal(voiceDeviceStatus(decoded).label, 'Ready')
})

test('voice devices preserve continuous settings and show when audio is streaming', () => {
  const decoded = decodeVoiceDevice({ ...device, continuousListening: true, requireAgentName: true, status: 'listening' })
  assert.equal(decoded.continuousListening, true)
  assert.equal(decoded.requireAgentName, true)
  assert.equal(voiceDeviceStatus(decoded).label, 'Listening')
  assert.equal(voiceDeviceStatus({ ...decoded, enabled: false }).label, 'Disabled')
})

test('voice devices reject malformed or incompatible listening options', () => {
  for (const bad of [
    { continuousListening: 'true' },
    { continuousListening: null },
    { requireAgentName: 1 },
    { requireAgentName: true },
    { continuousListening: false, requireAgentName: true },
  ]) {
    assert.throws(() => decodeVoiceDevice({ ...device, ...bad }), /Voice satellite data is invalid/)
  }
})

test('voice devices accept end-of-speech silence in 100 ms steps between 500 and 5000 ms', () => {
  for (const endSilenceMs of [500, 1600, 5000]) {
    assert.equal(decodeVoiceDevice({ ...device, endSilenceMs }).endSilenceMs, endSilenceMs)
  }
  for (const endSilenceMs of [400, 501, 2000.5, 5100, '2000', null]) {
    assert.throws(() => decodeVoiceDevice({ ...device, endSilenceMs }), /Voice satellite data is invalid/)
  }
})
