import test from 'node:test'
import assert from 'node:assert/strict'
import { createMediaCommandRuntime, lookupCloakUser, validateMediaCommand } from './bridge.mjs'

const operationId = '12345678-1234-1234-1234-123456789012'
const command = { type: 'media_capture', operationId, scopeId: 'server', conversationId: 'room',
  userId: 'speaker', publicationId: 'screen', mode: 'video', durationSeconds: 1 }
const session = { scopeId: 'server', conversationId: 'room', scope: 'room', canListen: true }

test('media commands reject excess fields, invalid modes/durations and malformed user lookup before capture', () => {
  for (const invalid of [{ ...command, mode: 'history' }, { ...command, durationSeconds: 31 },
    { ...command, durationSeconds: 1.5 }, { ...command, mode: 'image' },
    { ...command, outputPath: '/tmp/unowned' }, { ...command, userId: '' },
    { type: 'media_user', operationId, scopeId: 'server', conversationId: 'room', query: ' ' }])
    assert.throws(() => validateMediaCommand(invalid))
  assert.equal(validateMediaCommand({ ...command, mode: 'image', durationSeconds: undefined }).mode, 'image')
})

test('capture checks current room before loading native media and returns its exact joined result', async () => {
  const results = [], requests = []
  let current = null
  const runtime = createMediaCommandRuntime({ getSession: () => current,
    getRuntime: async () => { requests.push('loaded'); return { capture: async value => {
      requests.push(value); return { files: [{ path: 'owned.mp4' }] }
    } } }, emitResult: value => results.push(value) })
  await runtime.handle(command)
  assert.equal(requests.length, 0)
  assert.equal(results[0].succeeded, false)
  assert.equal(results[0].nativeSettled, true)
  current = session
  await runtime.handle(command)
  assert.equal(results[1].succeeded, true)
  assert.equal(results[1].nativeSettled, true)
  assert.deepEqual(results[1].result.files, [{ path: 'owned.mp4' }])
})

test('capture cancellation bypasses recording and preserves admission until the native task settles', async () => {
  let started, join
  const begun = new Promise(resolve => { started = resolve })
  const joined = new Promise(resolve => { join = resolve })
  const results = []
  const runtime = createMediaCommandRuntime({ getSession: () => session,
    getRuntime: () => ({ async capture(value, { signal }) {
      started()
      await new Promise(resolve => signal.addEventListener('abort', resolve, { once: true }))
      await joined
      signal.throwIfAborted()
    } }), emitResult: value => results.push(value) })
  const pending = runtime.handle(command)
  await begun
  runtime.cancel(operationId)
  await runtime.handle({ ...command, operationId: 'other' })
  assert.equal(results.length, 1)
  assert.match(results[0].error, /busy/)
  join()
  await pending
  assert.equal(results[1].operationId, operationId)
  assert.equal(results[1].succeeded, false)
  assert.equal(results[1].nativeSettled, true)
})

test('command shutdown closes admission and joins a cancelled user lookup before owner teardown', async () => {
  let started, join
  const begun = new Promise(resolve => { started = resolve })
  const joined = new Promise(resolve => { join = resolve })
  const results = []
  let searches = 0, settled = false
  const runtime = createMediaCommandRuntime({ getSession: () => session,
    getRuntime: () => assert.fail('User lookup must not create capture readers'),
    async lookupUser(value, signal) {
      searches++
      started()
      await new Promise(resolve => signal.addEventListener('abort', resolve, { once: true }))
      await joined
      signal.throwIfAborted()
    }, emitResult: value => results.push(value) })
  const lookup = { type: 'media_user', operationId, scopeId: 'server', conversationId: 'room', query: 'Alice' }
  const pending = runtime.handle(lookup)
  await begun
  runtime.close()
  const settlement = runtime.settled().then(() => { settled = true })
  await runtime.handle({ ...lookup, operationId: 'new-lookup' })
  assert.equal(searches, 1)
  assert.equal(settled, false)
  assert.equal(results.length, 1)
  assert.equal(results[0].succeeded, false)
  assert.match(results[0].error, /closed/)
  join()
  await Promise.all([pending, settlement])
  assert.equal(settled, true)
  assert.equal(results[1].operationId, operationId)
  assert.equal(results[1].nativeSettled, true)
  assert.equal(results[1].succeeded, false)
})

test('unconfirmed native cleanup poisons command admission and cannot authenticate file retirement', async () => {
  const failure = Object.assign(new Error('Reader ownership remains held.'), { mediaCleanupUnconfirmed: true })
  const results = [], shutdowns = []
  const runtime = createMediaCommandRuntime({ getSession: () => session,
    getRuntime: () => ({ async capture() { throw failure } }),
    emitResult: value => results.push(value), onCleanupUnconfirmed: reason => shutdowns.push(reason) })
  await runtime.handle(command)
  assert.equal(results[0].succeeded, false)
  assert.equal(results[0].nativeSettled, false)
  assert.deepEqual(shutdowns, [failure])
  await assert.rejects(runtime.settled(), error => error === failure)
  await runtime.handle({ ...command, operationId: 'another-capture' })
  assert.equal(results[1].succeeded, false)
  assert.match(results[1].error, /closed/)
  assert.equal(shutdowns.length, 1)
})

test('shutdown before the admitted task starts prevents deferred native initialization', async () => {
  const results = []
  const runtime = createMediaCommandRuntime({ getSession: () => session,
    getRuntime: () => assert.fail('Closed admission cannot initialize native media'),
    emitResult: value => results.push(value) })
  const pending = runtime.handle(command)
  runtime.close()
  await Promise.all([pending, runtime.settled()])
  assert.equal(results[0].succeeded, false)
  assert.equal(results[0].nativeSettled, true)
})

test('duplicate active operation IDs cannot authenticate retirement of an unsettled capture', async () => {
  let started, join
  const begun = new Promise(resolve => { started = resolve })
  const joined = new Promise(resolve => { join = resolve })
  const results = [], shutdowns = []
  const runtime = createMediaCommandRuntime({ getSession: () => session,
    getRuntime: () => ({ async capture(value, { signal }) {
      started()
      await new Promise(resolve => signal.addEventListener('abort', resolve, { once: true }))
      await joined
      signal.throwIfAborted()
    } }), emitResult: value => results.push(value), onCleanupUnconfirmed: reason => shutdowns.push(reason) })
  const pending = runtime.handle(command)
  await begun
  await runtime.handle(command)
  assert.equal(results.length, 1)
  assert.equal(results[0].operationId, operationId)
  assert.equal(results[0].nativeSettled, false)
  assert.equal(shutdowns.length, 1)
  join()
  await pending
  await assert.rejects(runtime.settled(), /closed, busy or exhausted/)
})

test('user prefix lookup uses the exact channel, preserves ambiguous candidates and filters streams by user', async () => {
  const activeClient = { user: { id: 'bot' }, voiceConnection: () => ({ serverId: 'server', channelId: 'room' }),
    voiceRoster: () => [{ userId: 'alice' }], async searchMembers(server, query, options) {
      assert.equal(server, 'server'); assert.equal(query, 'Al'); assert.equal(options.channelId, 'room')
      assert.equal(options.limit, 25)
      return ['alice', 'alex'].map(userId => ({ userId, username: userId, displayName: userId,
        nickname: '', isBot: false, status: 1, icon: null }))
    } }
  const result = await lookupCloakUser(activeClient,
    { type: 'media_user', operationId, scopeId: 'server', conversationId: 'room', query: 'Al' },
    new AbortController().signal, async () => [{ userId: 'alice', publicationId: 'screen' }, { userId: 'unrelated' }])
  assert.equal(result.users.length, 2)
  assert.equal(result.users[0].inVoice, true)
  assert.equal(result.users[1].inVoice, false)
  assert.deepEqual(result.streams, [{ userId: 'alice', publicationId: 'screen' }])
})

test('user lookup accepts a roster ID without claiming unavailable profile data, and never records', async () => {
  const client = { user: { id: 'bot' }, voiceConnection: () => ({ serverId: 'server', channelId: 'room' }),
    voiceRoster: () => [{ userId: 'aabbcc' }], searchMembers: () => assert.fail('Known room IDs do not need name search') }
  const result = await lookupCloakUser(client,
    { type: 'media_user', operationId, scopeId: 'server', conversationId: 'room', query: 'aabbcc' },
    new AbortController().signal)
  assert.deepEqual(result.users, [{ userId: 'aabbcc', profileAvailable: false, inVoice: true }])
  assert.deepEqual(result.streams, [])
})
