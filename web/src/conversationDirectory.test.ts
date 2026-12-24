import assert from 'node:assert/strict'
import test from 'node:test'
import {
  conversationDirectoryStep, createDirectoryRefresher, decodeConversationDirectoryChange, mergeConversationDirectory, stampConversationActivity,
} from './conversationDirectory.ts'

test('a conversations-changed event decodes to a change, and anything else to nothing', () => {
  assert.deepEqual(decodeConversationDirectoryChange('{"agentId":"a","conversationId":"c","change":"created"}'),
    { change: 'created', agentId: 'a', conversationId: 'c' })
  assert.deepEqual(decodeConversationDirectoryChange('{"agentId":"a","conversationId":"c","change":"deleted","extra":1}'),
    { change: 'deleted', agentId: 'a', conversationId: 'c' })
  assert.deepEqual(decodeConversationDirectoryChange('{"change":"resync"}'), { change: 'resync' })
  for (const invalid of [null, 5, '', 'not json', '[]', '{}', '{"change":"renamed","agentId":"a","conversationId":"c"}',
    '{"change":"changed","agentId":"a"}', '{"change":"changed","agentId":"","conversationId":"c"}', `{"change":"resync","pad":"${'x'.repeat(600)}"}`])
    assert.equal(decodeConversationDirectoryChange(invalid), null)
})

test('a change is acted on only by the page that lists its agent', () => {
  const created = { change: 'created', agentId: 'a', conversationId: 'c' } as const
  assert.deepEqual(conversationDirectoryStep(created, 'a'), { kind: 'reread', authoritative: false })
  assert.deepEqual(conversationDirectoryStep({ ...created, change: 'changed' }, 'a'), { kind: 'reread', authoritative: false })
  assert.deepEqual(conversationDirectoryStep({ ...created, change: 'deleted' }, 'a'), { kind: 'remove', conversationId: 'c' })
  assert.deepEqual(conversationDirectoryStep(created, 'b'), { kind: 'ignore' })
  assert.deepEqual(conversationDirectoryStep({ ...created, change: 'deleted' }, 'b'), { kind: 'ignore' })
  assert.deepEqual(conversationDirectoryStep({ change: 'resync' }, 'b'), { kind: 'reread', authoritative: true })
  // No agent is listed: there is no list to keep in step.
  assert.deepEqual(conversationDirectoryStep({ change: 'resync' }, null), { kind: 'ignore' })
  assert.deepEqual(conversationDirectoryStep(created, null), { kind: 'ignore' })
})

test('a background reread updates and adds rows without dropping what the page just made', () => {
  const shown = [
    { id: 'a', title: 'Alpha', model: 'm1', lastActivityAt: '2026-11-10T10:00:00Z' },
    { id: 'b', title: 'Beta', model: 'm1', lastActivityAt: '2026-11-10T12:00:00Z' },
    // Created by this page a moment ago: a read answered before that does not list it yet.
    { id: 'mine', title: 'New conversation', model: 'm1' },
  ]
  const read = [
    { id: 'c', title: 'Aardvark', model: 'm1', lastActivityAt: '2026-11-11T08:00:00Z' },
    { id: 'a', title: 'Renamed elsewhere', model: 'm2', lastActivityAt: '2026-11-10T11:00:00Z' },
    // This page already stamped a turn the read does not list yet: the later time is kept.
    { id: 'b', title: 'Beta', model: 'm1', lastActivityAt: '2026-11-09T12:00:00Z' },
  ]
  const merged = mergeConversationDirectory(shown, read, { authoritative: false, keep: 'a' })
  assert.deepEqual(merged.removed, [])
  assert.deepEqual(merged.changedProjects, [], 'no coding conversation changed')
  assert.deepEqual(merged.conversations, [
    { id: 'c', title: 'Aardvark', model: 'm1', lastActivityAt: '2026-11-11T08:00:00Z' },
    { id: 'b', title: 'Beta', model: 'm1', lastActivityAt: '2026-11-10T12:00:00Z' },
    { id: 'mine', title: 'New conversation', model: 'm1' },
    { id: 'a', title: 'Renamed elsewhere', model: 'm2', lastActivityAt: '2026-11-10T11:00:00Z' },
  ])
  assert.equal(shown[0].title, 'Alpha', 'the shown rows are not modified')
})

test('an authoritative reread drops rows that are gone, except the conversation on screen', () => {
  const shown = [{ id: 'a', title: 'Alpha' }, { id: 'b', title: 'Beta' }, { id: 'open', title: 'Open' }]
  const merged = mergeConversationDirectory(shown, [{ id: 'a', title: 'Alpha' }], { authoritative: true, keep: 'open' })
  assert.deepEqual(merged.removed, ['b'])
  assert.deepEqual(merged.conversations.map((row) => row.id), ['a', 'open'])
  assert.deepEqual(mergeConversationDirectory(shown, [], { authoritative: true, keep: null }).removed, ['a', 'b', 'open'])
})

test('a reread names the coding projects whose conversation lists are now stale', () => {
  const shown = [
    { id: 'kept', title: 'Kept', projectId: 'p-kept' },
    { id: 'renamed', title: 'Old name', projectId: 'p-renamed' },
    { id: 'gone', title: 'Gone', projectId: 'p-gone' },
    { id: 'chat', title: 'Chat', projectId: null },
    { id: 'moved', title: 'Moved', projectId: null },
  ]
  const read = [
    { id: 'kept', title: 'Kept', projectId: 'p-kept' },
    { id: 'renamed', title: 'New name', projectId: 'p-renamed' },
    { id: 'added', title: 'Added', projectId: 'p-added' },
    { id: 'chat', title: 'Chat renamed', projectId: null },
    { id: 'moved', title: 'Moved', projectId: 'p-moved' },
  ]
  assert.deepEqual(mergeConversationDirectory(shown, read, { authoritative: true, keep: null }).changedProjects.sort(), ['p-added', 'p-gone', 'p-moved', 'p-renamed'])
  // Without authority nothing is dropped, so the project of the missing row is not stale by this read.
  assert.deepEqual(mergeConversationDirectory(shown, read, { authoritative: false, keep: null }).changedProjects.sort(), ['p-added', 'p-moved', 'p-renamed'])
})

test('rereads are coalesced, and a request during a read makes it stale and owes one more', async () => {
  const timers: Array<(() => void) | null> = []
  const fire = () => { const next = timers.findIndex((timer) => timer !== null); const callback = timers[next]!; timers[next] = null; callback() }
  const waiting = () => timers.filter((timer) => timer !== null).length
  const runs: Array<{ authoritative: boolean; isCurrent: () => boolean; finish: () => void }> = []
  const refresher = createDirectoryRefresher((authoritative, isCurrent) =>
    new Promise<void>((finish) => { runs.push({ authoritative, isCurrent, finish }) }), 150, {
    set: (callback) => timers.push(callback) - 1,
    clear: (handle) => { timers[handle as number] = null },
  })
  const settle = () => new Promise<void>((resolve) => setImmediate(resolve))

  // A burst is one read.
  refresher.request(false); refresher.request(false); refresher.request(false)
  assert.equal(waiting(), 1)
  fire()
  assert.equal(runs.length, 1)
  assert.equal(runs[0].authoritative, false)
  assert.equal(runs[0].isCurrent(), true)

  // A resync arrives while it runs: the read is stale, nothing is scheduled until it ends, then one more runs.
  refresher.request(true)
  assert.equal(runs[0].isCurrent(), false)
  assert.equal(waiting(), 0)
  runs[0].finish(); await settle()
  assert.equal(waiting(), 1)
  fire()
  assert.equal(runs[1].authoritative, true)

  // That authoritative read is overtaken too: the next one is still authoritative.
  refresher.request(false)
  runs[1].finish(); await settle()
  fire()
  assert.equal(runs[2].authoritative, true)
  assert.equal(runs[2].isCurrent(), true)
  runs[2].finish(); await settle()
  assert.equal(waiting(), 0, 'nothing is owed after a current read')

  // A row removed by its own event starts no read ...
  refresher.supersede()
  assert.equal(waiting(), 0)
  // ... but makes a read in flight stale (it could list the removed row again), and that read is run once more.
  refresher.request(false); fire()
  assert.equal(runs[3].authoritative, false, 'once an authoritative read finished current, later ones are ordinary again')
  refresher.supersede()
  assert.equal(runs[3].isCurrent(), false)
  runs[3].finish(); await settle()
  assert.equal(waiting(), 1)
  fire()
  assert.equal(runs[4].isCurrent(), true)

  // A stopped refresher runs nothing.
  refresher.stop()
  assert.equal(runs[4].isCurrent(), false)
  runs[4].finish(); await settle()
  refresher.request(true); refresher.supersede()
  assert.equal(waiting(), 0)
  assert.equal(runs.length, 5)
})

test('a turn started elsewhere dates its listed row, and nothing else changes', () => {
  const event = decodeConversationDirectoryChange(JSON.stringify({ conversationId: 'c2', change: 'activity', at: '2026-11-11T12:00:00.5+00:00' }))
  assert.deepEqual(event, { change: 'activity', conversationId: 'c2', at: '2026-11-11T12:00:00.5+00:00' })
  // Whichever agent is listed: the event names no agent, and the list decides whether the conversation is in it.
  assert.deepEqual(conversationDirectoryStep(event!, 'agent-1'), { kind: 'activity', conversationId: 'c2', at: '2026-11-11T12:00:00.5+00:00' })
  assert.deepEqual(conversationDirectoryStep(event!, null), { kind: 'ignore' })
  for (const invalid of [{ change: 'activity', conversationId: 'c2' }, { change: 'activity', conversationId: 'c2', at: 'soon' }, { change: 'activity', at: '2026-11-11T12:00:00Z' }])
    assert.equal(decodeConversationDirectoryChange(JSON.stringify(invalid)), null)

  const list = [
    { id: 'c1', title: 'One', lastActivityAt: '2026-11-11T11:00:00Z' },
    { id: 'c2', title: 'Two', lastActivityAt: '2026-11-10T09:00:00Z' },
    { id: 'c3', title: 'Three', lastActivityAt: null },
  ]
  const stamped = stampConversationActivity(list, 'c2', '2026-11-11T12:00:00.5+00:00')
  assert.equal(stamped[1]!.lastActivityAt, '2026-11-11T12:00:00.5+00:00')
  assert.equal(stamped[0], list[0])
  assert.equal(stampConversationActivity(list, 'c3', '2026-11-11T12:00:00Z')[2]!.lastActivityAt, '2026-11-11T12:00:00Z')
  // Not listed (another agent's, a subagent's), or already known (this page sent the turn): the same list, no render.
  assert.equal(stampConversationActivity(list, 'other', '2026-11-11T12:00:00Z'), list)
  assert.equal(stampConversationActivity(stamped, 'c2', '2026-11-11T12:00:00Z'), stamped)
})
