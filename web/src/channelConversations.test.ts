import assert from 'node:assert/strict'
import test from 'node:test'
import { channelConversationBadge, channelConversationNote, decodeChannelConversations } from './channelConversations.ts'

const row = (overrides: Record<string, unknown> = {}) => ({ conversationId: 'c1', bindingId: 'b1', bindingName: 'Team / #general',
  channelType: 'cloak', channelMode: 'text', kind: 'channel', ...overrides })

test('channel conversations decode by conversation and refuse unknown shapes', () => {
  const decoded = decodeChannelConversations({ conversations: [row(), row({ conversationId: 'c2', kind: 'post' })] })
  assert.deepEqual([...decoded.keys()], ['c1', 'c2'])
  assert.equal(decoded.get('c2')?.kind, 'post')
  for (const invalid of [null, {}, { conversations: [row({ kind: 'other' })] }, { conversations: [row({ channelMode: 'video' })] },
    { conversations: [row({ bindingName: '' })] }])
    assert.throws(() => decodeChannelConversations(invalid), /invalid/)
})

test('the badge and the note say what kind of channel conversation it is and that typing stays in Harness', () => {
  const text = decodeChannelConversations({ conversations: [row()] }).get('c1')!
  assert.equal(channelConversationBadge(text), 'Cloak')
  assert.equal(channelConversationNote(text), 'Cloak · Team / #general: this channel’s messages. What you type here is answered only here, not in the channel.')
  assert.equal(channelConversationBadge({ ...text, channelMode: 'voice' }), 'Cloak voice')
  assert.match(channelConversationNote({ ...text, channelMode: 'voice' }), /voice channel’s transcript.*not spoken\.$/)
  assert.equal(channelConversationBadge({ ...text, kind: 'post' }), 'Cloak forum post')
  assert.match(channelConversationNote({ ...text, kind: 'post' }), /this forum post’s messages/)
  assert.equal(channelConversationBadge({ ...text, kind: 'template' }), 'Cloak forum defaults')
  assert.match(channelConversationNote({ ...text, kind: 'template' }), /No channel messages arrive here/)
})
