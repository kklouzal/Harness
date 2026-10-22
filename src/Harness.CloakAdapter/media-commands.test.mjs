import test from 'node:test'
import assert from 'node:assert/strict'
import { ChannelType } from '@cloak-software/bot-sdk'
import { createBindingRuntime, createMediaCommandRuntime, handleBindingTargetsCommand,
  handleMediaPermissionsUpdate, mediaCommandAuthorized, REQUIRED_PERMISSIONS,
  lookupCloakUser, validateMediaCommand } from './bridge.mjs'

const operationId = '12345678-1234-1234-1234-123456789012'
const command = { type: 'media_capture', operationId, scopeId: 'server', conversationId: 'room',
  userId: 'speaker', publicationId: 'screen', mode: 'video', durationSeconds: 1 }
const session = { scopeId: 'server', conversationId: 'room', scope: 'room', canListen: true }

function deferred() {
  let resolve
  const promise = new Promise(done => { resolve = done })
  return { promise, resolve }
}

function operationOrder(left, right) {
  return left.operationId < right.operationId ? -1 : left.operationId > right.operationId ? 1 : 0
}

function permissionSet(serverId = 'server', changes = {}) {
  return { serverId, effectiveRank: 1,
    ...Object.fromEntries(['administrator', ...REQUIRED_PERMISSIONS].map(name => [name, name !== 'administrator'])),
    ...changes }
}

async function activePermissionOperations(t, { ignoreAbort = false, initialization = null } = {}) {
  const state = { ready: true, generation: 1, invalidations: [], results: [], fatals: [], events: [],
    signals: {}, initializations: 0 }
  const permissions = new Map(['server', 'other-server'].map(scope => [scope, permissionSet(scope)]))
  const visible = new Map([['server', ['room', 'text']], ['other-server', ['elsewhere']]])
  const client = {
    permissions: scope => permissions.get(scope),
    can: (name, scope) => permissions.get(scope)?.administrator === true || permissions.get(scope)?.[name] === true,
    visibleChannelIds: scope => [...(visible.get(scope) ?? [])],
    async fetchChannels(scope) {
      return scope === 'server' ? [{ id: 'room', type: ChannelType.VOICE }, { id: 'text', type: ChannelType.TEXT }]
        : [{ id: 'elsewhere', type: ChannelType.VOICE }]
    },
  }
  const binding = createBindingRuntime(client, { emitEvent: () => {}, emitError: reason => assert.fail(reason) })
  binding.configure({ type: 'binding_targets', targets: [
    { scopeId: 'server', conversationId: 'room', threadId: null, conversationKind: 'group', routingMode: 'single', channelMode: 'voice' },
    { scopeId: 'server', conversationId: 'text', threadId: null, conversationKind: 'group', routingMode: 'single', channelMode: 'text' },
    { scopeId: 'other-server', conversationId: 'elsewhere', threadId: null, conversationKind: 'group', routingMode: 'single', channelMode: 'voice' },
  ] })
  for (const scope of permissions.keys()) binding.permissionVerdict(scope, 'initial-verdict', true)
  binding.initialReady()
  await binding.settled()
  const finish = deferred(), started = { capture: deferred(), lookup: deferred(), initialization: deferred() }
  const wait = async (kind, signal, result) => {
    state.signals[kind] = signal
    started[kind].resolve()
    await finish.promise
    if (!ignoreAbort) signal.throwIfAborted()
    return result
  }
  const media = createMediaCommandRuntime({ authorize: value => mediaCommandAuthorized(client, binding, value),
    getSession: () => state.ready ? session : null,
    getRuntime: async () => {
      state.initializations++
      started.initialization.resolve()
      if (initialization) await initialization.promise
      return { capture: (value, { signal }) => wait('capture', signal, { files: [{ path: 'owned.mp4' }] }) }
    },
    lookupUser: (value, signal) => wait('lookup', signal, { users: [{ userId: 'speaker' }], streams: [] }),
    emitResult: value => state.results.push(value) })
  const lookup = { type: 'media_user', operationId: '87654321-4321-4321-4321-210987654321',
    scopeId: 'server', conversationId: 'room', query: 'Speaker' }
  const notify = (value, options = {}) => {
    // Model the SDK's exact order: raw verdict -> cache publication -> event.
    if (Object.hasOwn(options, 'visibleIds')) {
      binding.permissionVerdict(value.serverId, JSON.stringify([value, options.visibleIds]), true)
      visible.set(value.serverId, options.visibleIds)
    }
    permissions.set(value.serverId, value)
    return handleMediaPermissionsUpdate(value, { activeClient: client, bindings: binding, commands: media,
      invalidateCapture: reason => { state.generation++; state.invalidations.push(reason) },
      emitEvent: value => state.events.push(value), observedAt: '2026-10-22T03:00:00.000Z',
      onFatal: reason => { state.fatals.push(reason); state.ready = false; binding.stop(); media.close() } })
  }
  t.after(async () => {
    initialization?.resolve()
    finish.resolve()
    binding.stop()
    media.close()
    await Promise.all([binding.settled(), media.settled()])
  })
  const pending = [media.handle(command), media.handle(lookup)]
  await Promise.all([started.lookup.promise, initialization ? started.initialization.promise : started.capture.promise])
  return { state, permissions, visible, client, binding, media, lookup, notify, finish, pending, started }
}

test('duplicate permission verdicts, selection replies and unrelated changes preserve active media owners', async t => {
  const { state, notify, finish, pending } = await activePermissionOperations(t)
  assert.equal(notify(permissionSet(), { visibleIds: ['room', 'text'] }), true)
  assert.equal(notify(permissionSet()), true) // UPDATE_CURRENT_SERVER has no new visibility catalog.
  assert.equal(notify(permissionSet('server', { voice_speak: false, message_send: false, effectiveRank: 2 })), true)
  assert.equal(notify(permissionSet('server', { administrator: true, voice_listen: false, view_text: false })), true)
  assert.equal(notify(permissionSet('other-server', { voice_listen: false }), { visibleIds: [] }), true)
  assert.equal(state.signals.capture.aborted, false)
  assert.equal(state.signals.lookup.aborted, false)
  assert.equal(state.ready, true)
  assert.equal(state.generation, 1)
  assert.deepEqual(state.invalidations, [])
  assert.deepEqual(state.results, [])
  finish.resolve()
  await Promise.all(pending)
  assert.deepEqual(state.results.toSorted(operationOrder).map(value => [value.operationId, value.succeeded, value.nativeSettled]),
    [[operationId, true, true], ['87654321-4321-4321-4321-210987654321', true, true]])
})

test('cancelled asynchronous capture and lookup cannot publish success even if the consumer ignores abort', async t => {
  const { state, media, finish, pending } = await activePermissionOperations(t, { ignoreAbort: true })
  media.cancelAll('Primary caller cancellation.')
  let joined = false
  const settlement = media.settled().then(() => { joined = true })
  await Promise.resolve()
  assert.equal(joined, false)
  assert.deepEqual(state.results, [])
  finish.resolve()
  await Promise.all([...pending, settlement])
  assert.equal(joined, true)
  assert.equal(state.results.length, 2)
  assert.equal(state.results.every(value => value.succeeded === false && value.nativeSettled === true
    && value.error === 'Primary caller cancellation.'), true)
})

test('completion rechecks current channel authority even without a matching notification', async t => {
  const { state, visible, finish, pending } = await activePermissionOperations(t, { ignoreAbort: true })
  visible.set('server', [])
  finish.resolve()
  await Promise.all(pending)
  assert.equal(state.results.length, 2)
  assert.equal(state.results.every(value => value.succeeded === false && value.nativeSettled === true
    && /do not authorize/.test(value.error)), true)
})

test('cancelled asynchronous stream discovery returns a joined failure even if discovery ignores abort', async t => {
  const started = deferred(), finish = deferred(), results = []
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
    getRuntime: () => ({ async streams() { started.resolve(); await finish.promise; return { streams: [] } } }),
    emitResult: value => results.push(value) })
  t.after(async () => { finish.resolve(); runtime.close(); await runtime.settled() })
  const pending = runtime.handle({ type: 'media_streams', operationId, scopeId: 'server', conversationId: 'room' })
  await started.promise
  runtime.cancel(operationId, 'Primary discovery cancellation.')
  assert.deepEqual(results, [])
  finish.resolve()
  await pending
  assert.deepEqual(results, [{ type: 'media_result', operationId, succeeded: false, nativeSettled: true,
    error: 'Primary discovery cancellation.' }])
})

test('known empty channel visibility revokes capture and lookup until joined, even after permission returns', async t => {
  const { state, notify, finish, pending, media } = await activePermissionOperations(t, { ignoreAbort: true })
  notify(permissionSet(), { visibleIds: [] })
  notify(permissionSet(), { visibleIds: [] })
  assert.equal(state.signals.capture.aborted, true)
  assert.equal(state.signals.lookup.aborted, true)
  assert.equal(state.generation, 2)
  assert.equal(state.invalidations.length, 1)
  assert.deepEqual(state.results, [])
  let joined = false
  const settlement = media.settled().then(() => { joined = true })
  notify(permissionSet(), { visibleIds: ['room', 'text'] })
  await media.handle({ ...command, operationId: 'still-owned' })
  assert.equal(joined, false)
  assert.match(state.results[0].error, /busy/)
  finish.resolve()
  await Promise.all([...pending, settlement])
  assert.deepEqual(state.results.slice(1).toSorted(operationOrder).map(value => [value.operationId, value.succeeded, value.nativeSettled, value.error]),
    [[operationId, false, true, 'Cloak permissions changed; media must be revalidated.'],
      ['87654321-4321-4321-4321-210987654321', false, true, 'Cloak permissions changed; media must be revalidated.']])
})

test('listen revocation stops recording while visible user lookup remains valid without voice input', async t => {
  const { state, notify, finish, pending, media } = await activePermissionOperations(t)
  notify(permissionSet('server', { voice_listen: false }))
  assert.equal(state.signals.capture.aborted, true)
  assert.equal(state.signals.lookup.aborted, false)
  assert.equal(state.invalidations.length, 1)
  finish.resolve()
  await Promise.all(pending)
  assert.equal(state.results.find(value => value.operationId === operationId).succeeded, false)
  assert.equal(state.results.find(value => value.operationId !== operationId).succeeded, true)
  await media.handle({ ...command, operationId: 'denied-before-native' })
  assert.equal(state.initializations, 1)
  assert.match(state.results.at(-1).error, /do not authorize/)
})

test('permission revocation during native initialization prevents reader startup and joins the pending owner', async t => {
  const initialization = deferred()
  const { state, notify, finish, pending, media } = await activePermissionOperations(t, { initialization })
  notify(permissionSet(), { visibleIds: [] })
  let joined = false
  const settlement = media.settled().then(() => { joined = true })
  await Promise.resolve()
  assert.equal(joined, false)
  assert.equal(state.signals.capture, undefined)
  assert.deepEqual(state.results, [])
  initialization.resolve()
  finish.resolve()
  await Promise.all([...pending, settlement])
  assert.equal(state.signals.capture, undefined)
  assert.equal(joined, true)
  assert.equal(state.results.length, 2)
  assert.equal(state.results.every(value => value.succeeded === false && value.nativeSettled === true), true)
})

test('permission refresh cannot publish physical readiness during pending media restoration', async t => {
  const { state, notify, finish, pending, media } = await activePermissionOperations(t)
  state.ready = false // Existing reconnect/key owner has not restored the media yet.
  notify(permissionSet())
  assert.equal(state.ready, false)
  assert.equal(state.generation, 1)
  assert.equal(state.signals.capture.aborted, false)
  finish.resolve()
  await Promise.all(pending)
  await media.handle({ ...command, operationId: 'pending-restore' })
  assert.equal(state.initializations, 1)
  assert.match(state.results.at(-1).error, /unavailable.*bound room/)
})

test('malformed permission event explicitly enters fatal containment and joins active media', async t => {
  const { state, notify, finish, pending, media } = await activePermissionOperations(t)
  assert.equal(notify(permissionSet('server', { voice_listen: null })), false)
  assert.equal(state.fatals.length, 1)
  assert.match(state.fatals[0].message, /invalid permissions metadata/)
  assert.equal(state.signals.capture.aborted, true)
  assert.equal(state.signals.lookup.aborted, true)
  assert.deepEqual(state.results, [])
  await media.handle({ ...command, operationId: 'after-invalid-event' })
  assert.match(state.results[0].error, /closed/)
  finish.resolve()
  await Promise.all(pending)
  assert.equal(state.results.slice(1).every(value => value.succeeded === false && value.nativeSettled === true), true)
})

test('malformed cached visibility explicitly enters fatal containment before publishing permission metadata', async t => {
  const { state, visible, notify, finish, pending } = await activePermissionOperations(t)
  visible.set('server', [null])
  assert.equal(notify(permissionSet()), false)
  assert.equal(state.events.length, 0)
  assert.match(state.fatals[0].message, /invalid channel visibility metadata/)
  assert.equal(state.signals.capture.aborted, true)
  assert.equal(state.signals.lookup.aborted, true)
  finish.resolve()
  await Promise.all(pending)
})

test('unknown SDK visibility differs from an authoritative empty catalog and route selection ignores thread order', async t => {
  const voice = { scopeId: 'server', conversationId: 'room', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'voice' }
  const thread = { ...voice, threadId: 'thread', channelMode: 'text' }
  let cached = permissionSet('server', { view_text: false })
  const client = { permissions: () => cached, visibleChannelIds: () => [], can: name => cached?.[name] === true,
    fetchChannels: async () => [{ id: 'room', type: ChannelType.VOICE }], fetchMessages: async () => [] }
  const binding = createBindingRuntime(client, { emitEvent: () => {}, emitError: reason => assert.fail(reason) })
  t.after(async () => { binding.stop(); await binding.settled() })
  binding.configure({ type: 'binding_targets', targets: [thread, voice] })
  binding.initialReady()
  assert.equal(mediaCommandAuthorized(client, binding, command), true)
  assert.equal(mediaCommandAuthorized(client, binding, { ...command, conversationId: 'unbound' }), false)
  binding.permissionVerdict('server', 'known-empty', true)
  assert.equal(mediaCommandAuthorized(client, binding, command), false)
  binding.disconnected()
  assert.equal(mediaCommandAuthorized(client, binding, command), false)
  binding.reconnected()
  assert.equal(mediaCommandAuthorized(client, binding, command), false)
  binding.configure({ type: 'binding_targets', targets: [] })
  binding.configure({ type: 'binding_targets', targets: [thread, voice] })
  assert.equal(mediaCommandAuthorized(client, binding, command), false)
  binding.configure({ type: 'binding_targets', targets: [thread] })
  assert.equal(mediaCommandAuthorized(client, binding, command), false)
  assert.equal(binding.forgetScopePermissions('server'), false)
  assert.equal(binding.hasChannelVisibilityVerdict('server'), true)
  cached = undefined // Actual SDK server removal retires both catalogs.
  assert.equal(binding.forgetScopePermissions('server'), true)
  const lookup = { type: 'media_user', scopeId: 'server', conversationId: 'room' }
  assert.equal(mediaCommandAuthorized(client, binding, lookup), false)
  cached = permissionSet()
  assert.equal(mediaCommandAuthorized(client, binding, lookup), true)
})

test('an authoritative empty verdict before target configuration remains a denial after configuration', async t => {
  const client = { permissions: () => permissionSet(), visibleChannelIds: () => [], can: () => true,
    fetchChannels: async () => [{ id: 'room', type: ChannelType.VOICE }] }
  const binding = createBindingRuntime(client, { emitEvent: () => {}, emitError: reason => assert.fail(reason) })
  t.after(async () => { binding.stop(); await binding.settled() })
  assert.equal(binding.permissionVerdict('server', 'before-configuration', true), false)
  binding.configure({ type: 'binding_targets', targets: [{ scopeId: 'server', conversationId: 'room', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'voice' }] })
  binding.initialReady()
  assert.equal(mediaCommandAuthorized(client, binding, command), false)
})

test('bound text lookup honors per-channel override and needs no listening permission or joined voice room', async t => {
  const { state, binding, client, media, notify, finish, pending, lookup } = await activePermissionOperations(t)
  finish.resolve()
  await Promise.all(pending)
  state.ready = false
  notify(permissionSet('server', { voice_listen: false }))
  const textLookup = { ...lookup, operationId: 'text-lookup', conversationId: 'text' }
  assert.equal(mediaCommandAuthorized(client, binding, textLookup), true)
  await media.handle(textLookup)
  assert.equal(state.results.at(-1).succeeded, true)
  notify(permissionSet('server', { voice_listen: false, view_text: false }), { visibleIds: ['text'] })
  assert.equal(mediaCommandAuthorized(client, binding, textLookup), true)
  await media.handle({ ...textLookup, operationId: 'text-override' })
  assert.equal(state.results.at(-1).succeeded, true)
  notify(permissionSet('server', { voice_listen: false, view_text: false }), { visibleIds: [] })
  assert.equal(mediaCommandAuthorized(client, binding, textLookup), false)
  await media.handle({ ...textLookup, operationId: 'text-revoked' })
  assert.equal(state.results.at(-1).succeeded, false)
})

async function activeBindingOperations(t) {
  const target = { scopeId: 'server', conversationId: 'room', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'voice' }
  const configuration = { type: 'binding_targets', targets: [target] }
  const finish = deferred(), started = { capture: deferred(), lookup: deferred() }
  const signals = {}, results = [], fatals = [], probes = []
  const binding = createBindingRuntime({ async fetchChannels() {
    probes.push({ captureAborted: signals.capture?.aborted, lookupAborted: signals.lookup?.aborted })
    return ['room', 'other-room'].map(id => ({ id, type: ChannelType.VOICE }))
  } }, { emitEvent: () => {}, emitError: reason => assert.fail(reason) })
  const waitForOwner = async (kind, signal, result) => {
    signals[kind] = signal
    started[kind].resolve()
    await finish.promise
    signal.throwIfAborted()
    return result
  }
  const captureResult = { files: [{ path: 'owned.mp4' }] }, lookupResult = { users: [{ userId: 'speaker' }], streams: [] }
  const media = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
    getRuntime: () => ({ capture: (value, { signal }) => waitForOwner('capture', signal, captureResult) }),
    lookupUser: (value, signal) => waitForOwner('lookup', signal, lookupResult),
    emitResult: value => results.push(value) })
  const dispatch = value => handleBindingTargetsCommand(value, binding, media, reason => {
    fatals.push(reason)
    // Production dispatch enters shutdown synchronously: quiesce stops binding
    // reconciliation and closes media admission before joining these owners.
    binding.stop()
    media.close()
  })
  t.after(async () => {
    finish.resolve()
    binding.stop()
    media.close()
    await Promise.all([binding.settled(), media.settled()])
  })
  assert.equal(dispatch(configuration), true)
  binding.initialReady()
  await binding.settled()
  const lookup = { type: 'media_user', operationId: '87654321-4321-4321-4321-210987654321',
    scopeId: 'server', conversationId: 'room', query: 'Speaker' }
  const pending = [media.handle(command), media.handle(lookup)]
  await Promise.all([started.capture.promise, started.lookup.promise])
  return { target, configuration, binding, media, dispatch, finish, pending, signals, results,
    fatals, probes, captureResult, lookupResult, lookup }
}

test('identical binding refreshes preserve active capture and user lookup through joined success', async t => {
  const state = await activeBindingOperations(t)
  for (let poll = 0; poll < 3; poll++) {
    assert.equal(state.dispatch(JSON.parse(JSON.stringify(state.configuration))), false)
    await state.binding.settled()
    assert.equal(state.signals.capture.aborted, false)
    assert.equal(state.signals.lookup.aborted, false)
  }
  assert.equal(state.probes.length, 1)
  assert.deepEqual(state.results, [])
  assert.deepEqual(state.fatals, [])
  state.finish.resolve()
  await Promise.all(state.pending)
  assert.deepEqual(state.results.toSorted(operationOrder), [
    { type: 'media_result', operationId, succeeded: true, nativeSettled: true, result: state.captureResult },
    { type: 'media_result', operationId: state.lookup.operationId, succeeded: true, nativeSettled: true, result: state.lookupResult },
  ])
})

test('changed or removed bindings abort old media before reconciliation and retain ownership until joined', async t => {
  for (const change of ['replace', 'remove']) await t.test(change, async t => {
    const state = await activeBindingOperations(t)
    const targets = change === 'remove' ? [] : [{ ...state.target, conversationId: 'other-room' }]
    assert.equal(state.dispatch({ type: 'binding_targets', targets }), true)
    assert.equal(state.signals.capture.aborted, true)
    assert.equal(state.signals.lookup.aborted, true)
    assert.equal(state.probes.length, 1)
    assert.deepEqual(state.results, [])
    let joined = false
    const settlement = state.media.settled().then(() => { joined = true })
    await state.binding.settled()
    assert.equal(joined, false)
    if (change === 'replace') assert.deepEqual(state.probes[1], { captureAborted: true, lookupAborted: true })
    else assert.equal(state.probes.length, 1)
    await state.media.handle({ ...command, operationId: 'other-operation' })
    assert.equal(state.results.length, 1)
    assert.equal(state.results[0].succeeded, false)
    assert.match(state.results[0].error, /busy/)
    state.finish.resolve()
    await Promise.all([...state.pending, settlement])
    assert.equal(joined, true)
    assert.deepEqual(state.results.slice(1).toSorted(operationOrder).map(result => [result.operationId, result.succeeded, result.nativeSettled, result.error]), [
      [operationId, false, true, 'Cloak channel bindings changed.'],
      [state.lookup.operationId, false, true, 'Cloak channel bindings changed.'],
    ])
    assert.deepEqual(state.fatals, [])
  })
})

test('invalid binding configuration retains fatal shutdown and joined cancellation of active media', async t => {
  const state = await activeBindingOperations(t)
  assert.equal(state.dispatch({ type: 'binding_targets', targets: [{ ...state.target, channelMode: 'invalid' }] }), false)
  assert.equal(state.fatals.length, 1)
  assert.match(state.fatals[0].message, /Invalid Cloak binding target/)
  assert.equal(state.signals.capture.aborted, true)
  assert.equal(state.signals.lookup.aborted, true)
  let joined = false
  const settlement = state.media.settled().then(() => { joined = true })
  await state.binding.settled()
  assert.equal(state.probes.length, 1)
  assert.equal(joined, false)
  assert.deepEqual(state.results, [])
  await state.media.handle({ ...command, operationId: 'after-fatal' })
  assert.equal(state.results.length, 1)
  assert.match(state.results[0].error, /closed/)
  state.finish.resolve()
  await Promise.all([...state.pending, settlement])
  assert.equal(joined, true)
  assert.deepEqual(state.results.slice(1).toSorted(operationOrder).map(result => [result.operationId, result.succeeded, result.nativeSettled]), [
    [operationId, false, true], [state.lookup.operationId, false, true],
  ])
})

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
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => current,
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
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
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
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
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
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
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
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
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
  const runtime = createMediaCommandRuntime({ authorize: () => true, getSession: () => session,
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

const lookupCommand = { type: 'media_user', operationId, scopeId: 'server', conversationId: 'room', query: 'NamedPerson' }
const member = { userId: 'stable-member-id', username: 'user', displayName: 'Display', nickname: 'Nick', isBot: false, status: 1, icon: null }

function lookupMembers(members) {
  return lookupCloakUser({ user: { id: 'bot' }, voiceConnection: () => null,
    async searchMembers() { return members } }, lookupCommand, new AbortController().signal)
}

test('SDK-normalized empty profile strings are preserved without inventing names or identity', async () => {
  const empty = { ...member, username: '', displayName: '', nickname: '' }
  const result = await lookupMembers([empty])
  const { icon, ...profile } = empty
  assert.deepEqual(result.users, [{ ...profile, avatarUrl: null, profileAvailable: true, inVoice: false }])
  assert.deepEqual(result.streams, [])
  for (const field of ['username', 'displayName', 'nickname']) {
    const mixed = await lookupMembers([{ ...member, [field]: '' }])
    assert.equal(mixed.users[0][field], '')
    assert.equal(mixed.users[0].userId, member.userId)
  }
  const maximum = await lookupMembers([{ ...member, username: '😀'.repeat(128), displayName: 'x'.repeat(256), nickname: '\t ' }])
  assert.equal(maximum.users[0].username, '😀'.repeat(128))
  assert.equal(maximum.users[0].displayName, 'x'.repeat(256))
  assert.equal(maximum.users[0].nickname, '\t ')
})

test('each profile field rejects invalid SDK values with a field-specific value-free diagnostic', async t => {
  const invalid = new Map([
    ['missing', undefined], ['null', null], ['number', 42], ['boolean', false], ['object', {}],
    ['oversize', 'private-sentinel-'.repeat(20)], ['NUL', 'private-sentinel-\0'],
    ['unpaired-high-surrogate', 'private-sentinel-\ud800'], ['unpaired-low-surrogate', 'private-sentinel-\udc00'],
  ])
  for (const field of ['username', 'displayName', 'nickname']) {
    for (const [kind, value] of invalid) {
      await t.test(`${field}/${kind}`, async () => {
        await assert.rejects(lookupMembers([{ ...member, [field]: value }]), error => {
          assert.equal(error.message, `Cloak returned invalid member metadata: ${field} must be bounded, well-formed NUL-free text.`)
          assert.equal(error.message.includes('private-sentinel'), false)
          return true
        })
      })
    }
  }
})

test('required stable IDs, duplicate IDs and typed bot/status fields remain strict without leaking values', async t => {
  for (const [field, invalid] of [
    ['userId', ['', null, undefined, 42, 'private-sentinel-'.repeat(20), 'private-sentinel-\0', '\ud800']],
    ['isBot', [null, undefined, 0, 'private-sentinel']],
    ['status', [null, undefined, 'private-sentinel', NaN, Infinity, Number.MAX_SAFE_INTEGER + 1]],
  ]) {
    for (const [index, value] of invalid.entries()) {
      await t.test(`${field}/${index}`, async () => {
        await assert.rejects(lookupMembers([{ ...member, [field]: value }]), error => {
          assert.match(error.message, new RegExp(`invalid member metadata: ${field} `))
          assert.equal(error.message.includes('private-sentinel'), false)
          return true
        })
      })
    }
  }
  await assert.rejects(lookupMembers([member, { ...member, userId: 'STABLEMEMBERID' }]),
    { message: 'Cloak returned invalid member metadata: userId is duplicated.' })
})
