import test from 'node:test'
import assert from 'node:assert/strict'
import {
  MAX_SWEEP_SEARCHES, VisibleNameCache, cleanName, createNamedLane, createOrderedEmitter, createVisibleNameResolver,
  envelopeWithVisibleNames, visibleName, withVisibleNames,
} from './visible-names.mjs'
import {
  inboundEnvelope, interactionInboundEnvelope, observeInteractionUser, observeMessageAuthor,
  prefetchVoiceNames, voiceUtteranceEvent,
} from './bridge.mjs'

const clock = (start = 1_000_000) => {
  let value = start
  return { now: () => value, advance: (milliseconds) => { value += milliseconds } }
}
const hit = (userId, username, displayName = '', nickname = '') =>
  ({ userId, username, displayName, nickname, icon: null, status: 0, isBot: false })
const deferred = () => {
  let resolve, reject
  const promise = new Promise((done, fail) => { resolve = done; reject = fail })
  return { promise, resolve, reject }
}
function fakeClient({ members = [], search = null } = {}) {
  const calls = []
  return {
    calls,
    client: {
      searchMembers: (scopeId, query, options) => {
        calls.push(['search', scopeId, query, options.limit])
        if (search) return search(scopeId, query, options)
        return Promise.resolve(members.filter(member => [member.username, member.displayName, member.nickname]
          .some(name => name.toLowerCase().startsWith(query.toLowerCase()))))
      },
    },
  }
}
const resolverFor = (fake, cache, overrides = {}) =>
  createVisibleNameResolver({ client: () => fake.client, cache, onFailure: () => {}, waitMs: 50, lookupTimeoutMs: 200,
    ...overrides })

test('visible name is the trimmed nickname, else display name, else username; a DM has no nickname', () => {
  assert.equal(visibleName({ username: 'ann', displayName: 'Ann B', nickname: ' Annie ' }), 'Annie')
  assert.equal(visibleName({ username: 'ann', displayName: 'Ann B', nickname: '' }), 'Ann B')
  assert.equal(visibleName({ username: 'ann', displayName: '  ', nickname: null }), 'ann')
  assert.equal(visibleName({ username: 'ann', displayName: 'Ann B', nickname: 'Annie' }, true), 'Ann B')
  assert.equal(visibleName({ username: '', displayName: '', nickname: '' }), null)
  assert.equal(visibleName(null), null)
  assert.equal(cleanName('x'.repeat(501)), null)
  assert.equal(cleanName('bad\0name'), null)
  assert.equal(cleanName('\uD800'), null)
  // Harness (.NET char.IsWhiteSpace) also reads U+0085 as blank and rejects a blank name.
  assert.equal(cleanName('\u0085'), null)
  assert.equal(cleanName('\u0085 Ann\u0085'), 'Ann')
  assert.equal(visibleName({ username: 'ann', displayName: 'Ann B', nickname: '\u0085' }), 'Ann B')
})

test('the cache merges complete profiles, usernames and observed names by source authority', () => {
  const time = clock()
  const cache = new VisibleNameCache({ now: time.now })
  cache.username('server', 'u-1', 'ann')
  assert.deepEqual([cache.entry('server', 'u-1').visibleName, cache.entry('server', 'u-1').complete], ['ann', false])
  cache.profile('server', 'U-1', hit('u-1', 'ann', 'Ann B', 'Annie'))
  assert.equal(cache.entry('server', 'u1').visibleName, 'Annie', 'IDs are normalized')
  assert.equal(cache.entry('server', 'u-1').fresh, true)
  // A username or one observed name never downgrades a complete profile.
  cache.username('server', 'u-1', 'ann')
  cache.observedName('server', 'u-1', 'Ann B')
  assert.equal(cache.entry('server', 'u-1').visibleName, 'Annie')
  // Nor does a partial interaction profile (an older backend sends null names).
  cache.profile('server', 'u-1', { username: null, displayName: 'Other', nickname: null }, false)
  assert.equal(cache.entry('server', 'u-1').visibleName, 'Annie')
  // Names are per server: the nickname does not leak into another server or a DM.
  assert.equal(cache.entry('other-server', 'u-1'), null)
  assert.equal(cache.entry(null, 'u-1'), null)
  // An observed name (forum starter, DM) is used until a complete profile arrives.
  cache.observedName('other-server', 'u-1', 'Ann B')
  cache.username('other-server', 'u-1', 'ann')
  assert.deepEqual([cache.entry('other-server', 'u-1').visibleName, cache.entry('other-server', 'u-1').username],
    ['Ann B', 'ann'])
  // A DM entry already held learns the account-wide display name from a server profile.
  cache.observedName(null, 'u-1', 'ann')
  cache.profile('server', 'u-1', hit('u-1', 'ann', 'Ann B', 'Annie'))
  assert.deepEqual([cache.entry(null, 'u-1').visibleName, cache.entry(null, 'u-1').complete], ['Ann B', true])
  assert.equal(cache.has(null, 'u-2'), false)
})

test('a complete profile expires after the TTL and the stale name stays the fallback', async () => {
  const time = clock()
  const cache = new VisibleNameCache({ ttlMs: 1_000, now: time.now })
  cache.profile('server', 'u-1', hit('u-1', 'ann', 'Ann B', 'Annie'))
  time.advance(999)
  assert.equal(cache.entry('server', 'u-1').fresh, true)
  time.advance(1)
  assert.equal(cache.entry('server', 'u-1').fresh, false)
  // Expiry makes the next resolution refresh the nickname by the known username.
  const fake = fakeClient({ members: [hit('u-1', 'ann', 'Ann B', 'Ann the Great')] })
  const resolver = resolverFor(fake, cache, { now: time.now })
  assert.equal(await resolver.resolve('server', 'u-1'), 'Ann the Great')
  assert.deepEqual(fake.calls, [['search', 'server', 'ann', 25]])
  // A refresh that fails keeps the stale (complete) name instead of dropping it.
  time.advance(1_000)
  const failing = fakeClient({ search: () => Promise.reject(new Error('offline')) })
  assert.equal(await resolverFor(failing, cache, { now: time.now }).resolve('server', 'u-1'), 'Ann the Great')
})

test('the cache is a bounded LRU', () => {
  const cache = new VisibleNameCache({ capacity: 3 })
  for (const id of ['a', 'b', 'c']) cache.username('server', id, `user-${id}`)
  assert.equal(cache.entry('server', 'a').visibleName, 'user-a')
  cache.username('server', 'd', 'user-d')
  assert.equal(cache.size, 3)
  assert.equal(cache.entry('server', 'b'), null, 'the least recently used entry is evicted')
  assert.equal(cache.entry('server', 'a').visibleName, 'user-a')
  assert.throws(() => new VisibleNameCache({ capacity: 0 }), /bounds/)
})

test('a miss resolves through one deduplicated member search and caches every hit', async () => {
  const cache = new VisibleNameCache()
  const pending = deferred()
  const fake = fakeClient({ search: () => pending.promise })
  const resolver = resolverFor(fake, cache, { waitMs: 1_000 })
  cache.username('server', 'u-1', 'ann')
  const first = resolver.resolve('server', 'u-1')
  const second = resolver.resolve('server', 'u-1')
  assert.ok(first instanceof Promise && second instanceof Promise)
  pending.resolve([hit('u-1', 'ann', 'Ann B', 'Annie'), hit('u-2', 'anna', 'Anna K', '')])
  assert.deepEqual(await Promise.all([first, second]), ['Annie', 'Annie'])
  assert.equal(fake.calls.length, 1)
  // The other hit is cached complete too, so it needs no lookup of its own.
  assert.equal(resolver.resolve('server', 'u-2'), 'Anna K')
  assert.equal(resolver.resolve('server', 'u-1'), 'Annie', 'a fresh profile answers synchronously')
  assert.equal(fake.calls.length, 1)
})

test('delivery waits at most the bound, the lookup is abandoned at its timeout, and a failure backs off', async () => {
  const time = clock()
  const cache = new VisibleNameCache({ now: time.now })
  let signal
  const fake = fakeClient({ search: (_, __, options) => { signal = options.signal; return new Promise(() => {}) } })
  const resolver = resolverFor(fake, cache, { now: time.now, waitMs: 20, lookupTimeoutMs: 60, failureBackoffMs: 5_000 })
  cache.username('server', 'u-1', 'ann')
  const started = performance.now()
  assert.equal(await resolver.resolve('server', 'u-1'), 'ann', 'the known username is sent after the wait')
  assert.ok(performance.now() - started < 1_000)
  assert.equal(resolver.pending, 1)
  await new Promise(resolve => setTimeout(resolve, 120))
  assert.equal(signal.aborted, true)
  assert.equal(resolver.pending, 0)
  assert.equal(resolver.resolve('server', 'u-1'), 'ann', 'within the backoff no lookup starts')
  assert.equal(fake.calls.length, 1)
  time.advance(5_000)
  assert.ok(resolver.resolve('server', 'u-1') instanceof Promise, 'after the backoff it is retried')
  resolver.close()
})

test('a failed lookup is reported once per distinct error per backoff, and the fallback name is still sent', async () => {
  const time = clock()
  const cache = new VisibleNameCache({ now: time.now })
  const reported = []
  let failure = 'offline'
  const fake = fakeClient({ search: () => Promise.reject(new Error(failure)) })
  const resolver = resolverFor(fake, cache, { now: time.now, failureBackoffMs: 5_000, burst: 100,
    onFailure: reason => reported.push(reason.message) })
  for (const id of ['a', 'b', 'c']) cache.username('server', id, `name-${id}`)
  assert.equal(await resolver.resolve('server', 'a'), 'name-a')
  assert.deepEqual(reported, ['offline'])
  // The same failure for other users within the backoff does not flood.
  assert.equal(await resolver.resolve('server', 'b'), 'name-b')
  assert.equal(await resolver.resolve('server', 'c'), 'name-c')
  assert.deepEqual(reported, ['offline'])
  // A different failure is reported at once; the first again only after its backoff.
  failure = 'forbidden'
  time.advance(5_000)
  assert.equal(await resolver.resolve('server', 'a'), 'name-a')
  failure = 'offline'
  assert.equal(await resolver.resolve('server', 'b'), 'name-b')
  assert.deepEqual(reported, ['offline', 'forbidden', 'offline'])
  assert.equal(fake.calls.length, 5)
  // A lookup stopped by close() is not a failure.
  time.advance(5_000)
  const stopped = resolver.resolve('server', 'c')
  resolver.close()
  await stopped
  assert.deepEqual(reported, ['offline', 'forbidden', 'offline'])
  assert.throws(() => createVisibleNameResolver({ client: () => fake.client, cache }), /failure reporter/)
})

test('lookups are rate-limited and bounded in flight', async () => {
  const time = clock()
  const cache = new VisibleNameCache({ now: time.now })
  const gates = []
  const fake = fakeClient({ search: (_, query) => {
    const gate = deferred()
    gates.push(() => gate.resolve([hit(query.replace('name-', ''), query)]))
    return gate.promise
  } })
  const resolver = resolverFor(fake, cache, { now: time.now, burst: 2, refillMs: 1_000, maxInFlight: 2, waitMs: 1 })
  for (const id of ['a', 'b', 'c']) cache.username('server', id, `name-${id}`)
  resolver.prefetch('server', 'a')
  resolver.prefetch('server', 'b')
  resolver.prefetch('server', 'c')
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(fake.calls.length, 2, 'two in flight at most')
  for (const release of gates.splice(0)) release()
  await new Promise(resolve => setImmediate(resolve))
  resolver.prefetch('server', 'c')
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(fake.calls.length, 2, 'the burst is spent')
  time.advance(1_000)
  resolver.prefetch('server', 'c')
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(fake.calls.length, 3, 'one token per refill interval')
  for (const release of gates.splice(0)) release()
  await new Promise(resolve => setImmediate(resolve))
  assert.equal(cache.entry('server', 'c').fresh, true)
})

test('a bare user ID is found by a rate-limited prefix sweep of member search', async () => {
  const time = clock()
  const cache = new VisibleNameCache({ now: time.now })
  const fake = fakeClient({ members: [hit('u-1', 'cam', 'Cam B', 'Cammy'), hit('u-2', 'bob')] })
  const resolver = resolverFor(fake, cache, { now: time.now, enumerationIntervalMs: 60_000, failureBackoffMs: 1 })
  assert.equal(await resolver.resolve('server', 'u-1'), 'Cammy')
  // The sweep stops at the prefix that found the user; its complete profile needs no further search.
  assert.deepEqual(fake.calls, [['search', 'server', 'a', 25], ['search', 'server', 'b', 25], ['search', 'server', 'c', 25]])
  // Only the wanted user (and users already held) are recorded from the sweep.
  assert.equal(cache.has('server', 'u-2'), false)
  // Another bare ID in the same server waits for the next sweep interval.
  time.advance(10)
  assert.equal(resolver.resolve('server', 'u-3'), null)
  assert.equal(fake.calls.length, 3)
})

test('bare IDs looked up while a sweep runs join it, and it runs until it found them all', async () => {
  const cache = new VisibleNameCache()
  const fake = fakeClient({ members: [hit('u-1', 'ann'), hit('u-2', 'dan'), hit('u-3', 'zed')] })
  const resolver = resolverFor(fake, cache, { waitMs: 10_000 })
  // A voice room's participants, prefetched together.
  const names = await Promise.all([resolver.resolve('server', 'u-1'), resolver.resolve('server', 'u-2')])
  assert.deepEqual(names, ['ann', 'dan'])
  assert.deepEqual(fake.calls.map(call => call[2]), ['a', 'b', 'c', 'd'])
  // The user nobody asked for is not recorded.
  assert.equal(cache.has('server', 'u-3'), false)
})

test('a full prefix is narrowed, and the sweep is bounded', async () => {
  const cache = new VisibleNameCache()
  const crowd = Array.from({ length: 30 }, (_, index) => hit(`a-${index}`, `a${String.fromCharCode(97 + (index % 26))}${index}`))
  const fake = fakeClient({ members: [...crowd, hit('u-1', 'azz', 'Zed')],
    search: (scopeId, query) => Promise.resolve([...crowd, hit('u-1', 'azz', 'Zed')]
      .filter(member => member.username.startsWith(query)).slice(0, 25)) })
  const resolver = resolverFor(fake, cache, { waitMs: 10_000 })
  assert.equal(await resolver.resolve('server', 'u-1'), 'Zed')
  const queries = fake.calls.map(call => call[2])
  // 'a' filled its 25 hits without the user, so its two-character prefixes follow the one-character ones.
  assert.deepEqual(queries.slice(0, 2), ['a', 'b'])
  assert.equal(queries.at(-1), 'az')
  assert.ok(queries.length <= MAX_SWEEP_SEARCHES)

  const missing = fakeClient({ search: () => Promise.resolve(Array.from({ length: 25 }, (_, index) => hit(`x-${index}`, 'x'))) })
  const bounded = resolverFor(missing, new VisibleNameCache(), { waitMs: 10_000 })
  assert.equal(await bounded.resolve('server', 'nobody'), null)
  assert.equal(missing.calls.length, MAX_SWEEP_SEARCHES)
})

test('a DM never looks names up: it answers from what interactions and messages showed', () => {
  const cache = new VisibleNameCache()
  const fake = fakeClient()
  const resolver = resolverFor(fake, cache)
  assert.equal(resolver.resolve(null, 'u-1'), null)
  observeInteractionUser(cache, { userId: 'u-1', serverId: null,
    user: { id: 'u-1', username: 'ann', displayName: 'Ann B', nickname: null } })
  assert.equal(resolver.resolve(null, 'u-1'), 'Ann B')
  assert.deepEqual(fake.calls, [])
})

test('messages feed the cache by what their name field means', () => {
  const cache = new VisibleNameCache()
  observeMessageAuthor(cache, { authorId: 'u-1', authorName: 'ann', serverId: 'server', isDM: false, starter: false })
  assert.deepEqual([cache.entry('server', 'u-1').username, cache.entry('server', 'u-1').visibleName], ['ann', 'ann'])
  observeMessageAuthor(cache, { authorId: 'u-2', authorName: 'Bob B', serverId: 'server', isDM: false, starter: true })
  assert.deepEqual([cache.entry('server', 'u-2').username, cache.entry('server', 'u-2').visibleName], [null, 'Bob B'])
  observeMessageAuthor(cache, { authorId: 'u-3', authorName: 'Cy', serverId: null, isDM: true })
  assert.equal(cache.entry(null, 'u-3').visibleName, 'Cy')
  // History pages carry no name.
  observeMessageAuthor(cache, { authorId: 'u-4', authorName: '', serverId: 'server', isDM: false })
  assert.equal(cache.has('server', 'u-4'), false)
})

test('interactions carry the clicker visible name and feed the cache', () => {
  const user = { id: 'u-1', username: 'ann', displayName: 'Ann B', nickname: 'Annie' }
  const click = { id: 'click', messageId: 'card', userId: 'u-1', serverId: 'server', channelId: 'channel',
    threadId: null, postId: null, createdAt: null, user }
  assert.equal(interactionInboundEnvelope(click, '1', {}).userDisplayName, 'Annie')
  assert.equal(interactionInboundEnvelope(click, '1', {}).userName, 'ann')
  assert.equal(interactionInboundEnvelope({ ...click, user: { ...user, username: null } }, '1', {}).userName, null)
  assert.equal(interactionInboundEnvelope({ ...click, user: { ...user, id: 'someone-else' } }, '1', {}).userName, null)
  assert.equal(interactionInboundEnvelope({ ...click, serverId: null, channelId: 'dm',
    user: { ...user, nickname: null } }, '1', {}).userDisplayName, 'Ann B')
  assert.equal(interactionInboundEnvelope({ ...click, user: { ...user, id: 'someone-else' } }, '1', {}).userDisplayName, null)
  assert.equal(interactionInboundEnvelope({ ...click, user: undefined }, '1', {}).userDisplayName, null)
  const cache = new VisibleNameCache()
  observeInteractionUser(cache, click)
  assert.deepEqual([cache.entry('server', 'u-1').visibleName, cache.entry('server', 'u-1').complete], ['Annie', true])
  // An older backend's null names are not a complete profile.
  observeInteractionUser(cache, { ...click, userId: 'u-2', user: { id: 'u-2', username: null, displayName: 'Bo', nickname: null } })
  assert.deepEqual([cache.entry('server', 'u-2').visibleName, cache.entry('server', 'u-2').complete], ['Bo', false])
})

test('voice utterances carry the cached speaker name and prefetch the room roster', () => {
  const cache = new VisibleNameCache()
  const fake = fakeClient()
  const resolver = resolverFor(fake, cache)
  const connection = { serverId: 'server', channelId: 'voice' }
  const event = (identity) => voiceUtteranceEvent('id', connection, identity, null, '/tmp/media/id.wav',
    { endedAt: '2026-10-27T00:00:00.000Z' }, resolver)
  assert.equal(event('u-1').userDisplayName, null, 'a miss sends no name rather than waiting')
  cache.profile('server', 'u-1', hit('u-1', 'ann', 'Ann B', 'Annie'))
  assert.equal(event('u-1').userDisplayName, 'Annie')
  assert.equal(event('u-1').userName, 'ann')
  assert.equal(event('u-1').type, 'voice_utterance')

  const prefetched = []
  prefetchVoiceNames({ user: { id: 'bot' }, voiceConnection: () => connection,
    voiceRoster: () => [{ userId: 'u-2' }, { userId: 'bot' }, { userId: '' }] },
  { prefetch: (...args) => prefetched.push(args) })
  assert.deepEqual(prefetched, [['server', 'u-2']])
  prefetchVoiceNames({ voiceConnection: () => null }, { prefetch: () => assert.fail('no room') })
})

test('message envelopes carry the author and replied-to author visible names', async () => {
  const cache = new VisibleNameCache()
  cache.profile('server', 'u-1', hit('u-1', 'ann', 'Ann B', 'Annie'))
  cache.profile('server', 'u-2', hit('u-2', 'bob', 'Bob B', ''))
  const resolver = resolverFor(fakeClient(), cache)
  const msg = { content: 'agreed', authorId: 'u-1', authorName: 'ann', messageId: 'm1', serverId: 'server',
    channelId: 'channel', isDM: false, threadId: null, threadParentId: null, createdAt: null,
    repliedTo: { messageId: 'prior', authorId: 'u-2', content: 'ship it', createdAt: null } }
  const named = envelopeWithVisibleNames(resolver, inboundEnvelope(msg, null), { authorHint: msg.authorName })
  assert.equal(named.userDisplayName, 'Annie')
  // The username travels beside the visible name; Core shows it when the two differ.
  assert.equal(named.userName, 'ann')
  // The replied-to author's username travels too: Core names them like a sender label.
  assert.deepEqual(named.repliedTo, { messageId: 'prior', userId: 'u-2', occurredAt: null, content: 'ship it',
    userDisplayName: 'Bob B', userName: 'bob' })
  // The bot's own messages are named by its username hint until a lookup answers.
  const fake = fakeClient({ members: [hit('bot', 'harness-bot', '', 'Harness')] })
  const looked = await envelopeWithVisibleNames(resolverFor(fake, cache), inboundEnvelope({ ...msg,
    repliedTo: { messageId: 'own', authorId: 'bot', content: 'hi', createdAt: null } }, null),
  { authorHint: msg.authorName, self: { id: 'bot', username: 'harness-bot' } })
  assert.equal(looked.repliedTo.userDisplayName, 'Harness')
  assert.equal(looked.repliedTo.userName, 'harness-bot')
  assert.deepEqual(fake.calls, [['search', 'server', 'harness-bot', 25]])
  // Unknown names fall back to the author name the message carried, and to null for a reply.
  assert.deepEqual(withVisibleNames({ userDisplayName: 'ann', repliedTo: { userId: 'x', userDisplayName: null } }, null, null),
    { userDisplayName: 'ann', userName: null, repliedTo: { userId: 'x', userDisplayName: null, userName: null } })
  assert.equal(withVisibleNames({ userDisplayName: 'Ann', userName: ' ann ', repliedTo: null }, null, null).userName, 'ann')
  assert.equal(withVisibleNames({ userDisplayName: 'Ann', userName: 'stale', repliedTo: null }, null, null, 'ann').userName, 'ann')
  assert.equal(withVisibleNames({ userDisplayName: null, repliedTo: null }, null, 'ignored').repliedTo, null)
  // The carried fallback is cleaned like cached names: a blank one is no name.
  assert.deepEqual(withVisibleNames({ userDisplayName: ' \u0085 ', repliedTo: { userId: 'x', userDisplayName: ' Bo ' } }, null, null),
    { userDisplayName: null, userName: null, repliedTo: { userId: 'x', userDisplayName: 'Bo', userName: null } })
})

test('the ordered emitter keeps push order while an envelope waits for its names', async () => {
  const emitted = []
  const lane = createOrderedEmitter(value => emitted.push(value))
  lane.push('first')
  assert.deepEqual(emitted, ['first'], 'nothing waiting: emitted synchronously')
  const slow = deferred()
  lane.push(slow.promise)
  lane.push('edit of the slow message')
  lane.push(Promise.resolve('third'))
  assert.equal(lane.pending, 3)
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(emitted, ['first'])
  slow.resolve('slow message')
  await lane.settled()
  assert.deepEqual(emitted, ['first', 'slow message', 'edit of the slow message', 'third'])
  assert.equal(lane.pending, 0)
  const failures = []
  const failing = createOrderedEmitter(value => emitted.push(value), reason => failures.push(reason.message))
  failing.push(Promise.reject(new Error('boom')))
  failing.push('after')
  await failing.settled()
  assert.deepEqual([failures, emitted.at(-1)], [['boom'], 'after'])
})

test('close() ends lookups in flight at once and starts no further SDK call', async () => {
  const cache = new VisibleNameCache()
  const members = deferred()
  const calls = []
  const client = {
    // A search that ignores its abort signal.
    searchMembers: (scopeId, query) => { calls.push(['search', scopeId, query]); return members.promise },
  }
  const resolver = createVisibleNameResolver({ client: () => client, cache, onFailure: () => {},
    waitMs: 10_000, lookupTimeoutMs: 10_000 })
  const waiting = resolver.resolve('server', 'u-1')
  assert.ok(waiting instanceof Promise)
  await new Promise(resolve => setImmediate(resolve))
  const started = performance.now()
  resolver.close()
  assert.equal(await waiting, null)
  assert.ok(performance.now() - started < 1_000, 'the wait ends at close(), not at its bound')
  // The sweep's search answering after close() starts no further search.
  members.resolve([])
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(calls, [['search', 'server', 'a']])
  assert.equal(resolver.pending, 0)
  assert.equal(resolver.resolve('server', 'u-2', 'bob'), null, 'after close() only the cache answers')
})

test('the named lane keeps push order and, with a backlog, names new envelopes from the cache only', async () => {
  const cache = new VisibleNameCache()
  cache.username('server', 'u-1', 'ann')
  cache.username('server', 'u-2', 'bob')
  const pending = deferred()
  const fake = fakeClient({ search: () => pending.promise })
  const resolver = resolverFor(fake, cache, { waitMs: 10_000, lookupTimeoutMs: 10_000 })
  const emitted = []
  const lane = createNamedLane({ emit: value => emitted.push(value), resolver,
    self: () => ({ id: 'bot', username: 'harness' }), maxPending: 1 })
  const envelope = (messageId, userId) => ({ type: 'inbound', messageId, userId, scopeId: 'server',
    conversationKind: 'group', userDisplayName: null, repliedTo: null })
  lane.pushNamed(envelope('m1', 'u-1'), 'ann')
  // One event waits: the next envelope takes the cached username without a lookup.
  lane.pushNamed(envelope('m2', 'u-2'), 'bob')
  lane.push({ type: 'message_mutation', messageId: 'm1' })
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(fake.calls, [['search', 'server', 'ann', 25]])
  assert.deepEqual(emitted, [])
  pending.resolve([hit('u-1', 'ann', 'Ann B', 'Annie')])
  await lane.settled()
  assert.deepEqual(emitted.map(value => [value.messageId, value.userDisplayName ?? value.type]),
    [['m1', 'Annie'], ['m2', 'bob'], ['m1', 'message_mutation']])
})
