import test from 'node:test'
import assert from 'node:assert/strict'
import { parseStartup } from './bridge.mjs'

const startup = {
  mode: 'runtime', token: 'fixture.payload.signature',
  keystorePath: '/tmp/owned-native-observation.keys', mediaRoot: '/tmp/owned-native-observation-media',
  commands: [], inboundAttachmentMaxBytes: 25 * 1024 * 1024,
  outboundAttachmentLimits: { maxFiles: 8, maxFileBytes: 10 * 1024 * 1024, maxTotalBytes: 25 * 1024 * 1024 },
}
const generation = (name) => import(`./bridge.mjs?native-observation-test=${name}`)
const scopeEvent = (bridge, wall) => bridge.topologyEnvelope('scope_available', { id: 'owned-scope' }, wall)

test('production clock burst reproduces restart staleness without a persisted floor', async () => {
  const previous = await generation('unseeded-old')
  const wall = 1_700_000_000_000
  let last
  for (let index = 0; index < 100; index++) last = scopeEvent(previous, wall)
  const persisted = Date.parse(last.occurredAt)
  const restarted = await generation('unseeded-new')
  assert.equal(persisted, wall + 99)
  assert.equal(Date.parse(scopeEvent(restarted, wall).occurredAt), wall)
  assert.equal(wall > persisted, false)
})

test('startup floor seeds the actual restarted clock strictly above every previous observation', async () => {
  const previous = await generation('seeded-old')
  const wall = 1_700_000_000_000
  let last
  for (let index = 0; index < 100; index++) last = scopeEvent(previous, wall)
  const floor = Date.parse(last.occurredAt)
  const restarted = await generation('seeded-new')
  const config = restarted.parseStartup({ ...startup, nativeObservedAtFloor: floor })
  restarted.seedNativeObservedAt(config.nativeObservedAtFloor)
  const first = scopeEvent(restarted, wall)
  const second = scopeEvent(restarted, wall)
  assert.equal(Date.parse(first.occurredAt), floor + 1)
  assert.equal(Date.parse(second.occurredAt), floor + 2)
  assert.notEqual(first.eventKey, last.eventKey)
})

test('millisecond wire floor remains strictly newer than retained microsecond precision', async () => {
  const bridge = await generation('microsecond')
  const floorMilliseconds = Date.parse('2050-07-17T12:00:00.123456Z')
  const exactFloorMicroseconds = BigInt(floorMilliseconds) * 1000n + 456n
  const config = bridge.parseStartup({ ...startup, nativeObservedAtFloor: floorMilliseconds })
  bridge.seedNativeObservedAt(config.nativeObservedAtFloor)
  const observed = Date.parse(scopeEvent(bridge, 1_700_000_000_000).occurredAt)
  assert.equal(observed, floorMilliseconds + 1)
  assert.ok(BigInt(observed) * 1000n > exactFloorMicroseconds)
})

test('empty first-start floor stays null and reseeding cannot reset a live clock', async () => {
  const bridge = await generation('empty-and-reseed')
  const config = bridge.parseStartup(startup)
  assert.equal(config.nativeObservedAtFloor, null)
  bridge.seedNativeObservedAt(config.nativeObservedAtFloor)
  assert.equal(Date.parse(scopeEvent(bridge, 1000).occurredAt), 1000)
  bridge.seedNativeObservedAt(5000)
  assert.equal(Date.parse(scopeEvent(bridge, 1000).occurredAt), 5001)
  bridge.seedNativeObservedAt(1)
  assert.equal(Date.parse(scopeEvent(bridge, 1000).occurredAt), 5002)
})

test('valid signed historic floor is preserved while the current wall observation naturally outranks it', async () => {
  const bridge = await generation('signed-historic')
  const floor = Date.parse('1960-01-01T00:00:00.123456Z')
  assert.equal(floor, -315_619_199_877)
  const config = bridge.parseStartup({ ...startup, nativeObservedAtFloor: floor })
  assert.equal(config.nativeObservedAtFloor, floor)
  bridge.seedNativeObservedAt(config.nativeObservedAtFloor)
  const now = 1_700_000_000_000
  assert.equal(Date.parse(scopeEvent(bridge, now).occurredAt), now)
  assert.equal(config.nativeObservedAtFloor, floor)
})

test('actual DateTime range and strict-newer exhaustion cannot emit Date10000', async () => {
  const minimum = -62_135_596_800_000
  const maximum = 253_402_300_799_999
  const bridge = await generation('datetime-exhaustion')
  assert.equal(bridge.parseStartup({ ...startup, nativeObservedAtFloor: minimum }).nativeObservedAtFloor, minimum)
  assert.throws(() => bridge.parseStartup({ ...startup, nativeObservedAtFloor: maximum }), /native observation clock is exhausted/)
  assert.throws(() => bridge.seedNativeObservedAt(maximum), /native observation clock is exhausted/)
  bridge.seedNativeObservedAt(maximum - 1)
  assert.equal(scopeEvent(bridge, 1000).occurredAt, '9999-12-31T23:59:59.999Z')
  assert.throws(() => scopeEvent(bridge, 1000), /native observation clock is exhausted/)
})

test('malformed floor fails the startup boundary and seed without coercion', async () => {
  const bridge = await generation('invalid')
  for (const floor of ['0', false, {}, NaN, Infinity, -Infinity, -62_135_596_800_001, 0.1, 253_402_300_800_000, Number.MAX_SAFE_INTEGER]) {
    assert.throws(() => parseStartup({ ...startup, nativeObservedAtFloor: floor }), /Invalid Cloak bridge startup/)
    assert.throws(() => bridge.seedNativeObservedAt(floor), /Invalid Cloak native observation timestamp floor/)
  }
})
