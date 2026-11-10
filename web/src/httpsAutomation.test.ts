import assert from 'node:assert/strict'
import test from 'node:test'
import { AcknowledgedResponseError, api, ApiError } from './appApi.ts'
import { sessionTransport } from './sessionTransport.ts'
import { latestRequestGuard } from './appState.ts'
import { decodeHttpsAutomationStatus, httpsConfigurationBody, rootCertificatePath, transitionRootGeneration } from './httpsAutomation.ts'

// These requests go through the session choke point, as every /api/ request does.
sessionTransport.bind({ sessionContext: 'context-under-test', userId: 'user-under-test' })

const status = { supported: true, configured: true, hostname: 'new.example', state: 'ready', message: null,
  httpsUrl: 'https://new.example/', externalAddress: null, notBefore: null, notAfter: null, renewAt: null,
  caCertificateAvailable: false, caNotAfter: null, certificateDurationDays: 825, certificateRenewBeforeDays: 95 }

test('HTTP acknowledgement occurs exactly once before JSON/204, never for rejection or network failure', async (t) => {
  let response: Response | Error = Response.json(status)
  t.mock.method(globalThis, 'fetch', async () => { if (response instanceof Error) throw response; return response })
  const observed: string[] = []
  assert.deepEqual(await api('/api/https', undefined, () => observed.push('200')), status)
  response = new Response(null, { status: 204 })
  assert.equal(await api('/api/https', undefined, () => observed.push('204')), undefined)
  response = new Response('{invalid', { status: 200, headers: { 'Content-Type': 'application/json' } })
  await assert.rejects(api('/api/https', undefined, () => observed.push('malformed')), error => {
    assert.ok(error instanceof AcknowledgedResponseError)
    assert.equal(error.status, 200)
    assert.ok(error.cause instanceof SyntaxError)
    assert.equal(error instanceof ApiError, false)
    return true
  })
  response = Response.json({ error: 'Rejected' }, { status: 503 })
  await assert.rejects(api('/api/https', undefined, () => observed.push('rejected')), ApiError)
  response = new Error('Network unavailable')
  await assert.rejects(api('/api/https', undefined, () => observed.push('network')), /Network unavailable/)
  assert.deepEqual(observed, ['200', '204', 'malformed'])
})

test('an acknowledged write invalidates a held status read, its error and its finally', async () => {
  const generation = { current: 0 }
  const controller = new AbortController()
  const isCurrent = latestRequestGuard(generation, controller.signal)
  const effects: string[] = []
  let finish!: () => void
  const old = new Promise<void>((resolve) => { finish = resolve }).then(() => {
    if (isCurrent()) effects.push('old hostname/status')
    throw new Error('old read failed')
  }).catch(() => { if (isCurrent()) effects.push('old error') })
    .finally(() => { if (isCurrent()) effects.push('old loading cleanup') })
  generation.current++
  controller.abort()
  effects.push('HTTP acknowledged; status unverified')
  effects.push(decodeHttpsAutomationStatus(status).hostname!)
  finish()
  await old
  assert.deepEqual(effects, ['HTTP acknowledged; status unverified', 'new.example'])
})

test('malformed metadata never proves HTTPS configuration or readiness', () => {
  assert.deepEqual(decodeHttpsAutomationStatus(status), status)
  for (const value of [null, {}, [], { ...status, supported: 'true' }, { ...status, hostname: null },
    { ...status, certificateDurationDays: '825' }, { ...status, certificateDurationDays: 2_147_483_648 },
    { ...status, notAfter: 'invalid' }, { ...status, httpsUrl: null }])
    assert.throws(() => decodeHttpsAutomationStatus(value), /metadata/)
})

const companion = { hostname: 'c.example', previousHostname: null, url: 'https://c.example', state: 'ready', message: null, externalAddress: '172.16.8.19',
  notAfter: null, deviceCaReady: true, deviceCaNotAfter: null, proxyCertificateStale: false }
const trust = { generation: 1, phase: 'stable', transitionGeneration: null, transitionStartedAt: null, transitionCutoverAt: null, failure: null, rotatorFailure: null,
  rotatorLastRunAt: null, rootNotAfter: '2046-09-01T00:00:00Z', rootExpiryWarning: false, downloadableGenerations: [1] }

test('companion and trust status are validated, and absent on a deployment without them', () => {
  assert.equal(decodeHttpsAutomationStatus(status).companion, undefined)
  assert.equal(decodeHttpsAutomationStatus({ ...status, companion: null, trust: null }).trust, null)
  assert.equal(decodeHttpsAutomationStatus({ ...status, companion, trust }).companion?.externalAddress, '172.16.8.19')
  for (const value of [{ ...status, companion: { ...companion, state: 'other' } }, { ...status, companion: { ...companion, deviceCaReady: 'yes' } },
    { ...status, trust: { ...trust, phase: 'other' } }, { ...status, trust: { ...trust, downloadableGenerations: ['1'] } }, { ...status, trust: { ...trust, rootNotAfter: 'soon' } }])
    assert.throws(() => decodeHttpsAutomationStatus(value), /metadata/)
})

test('the companion hostname is written only when changed, and clearing it is an explicit null', () => {
  const decoded = decodeHttpsAutomationStatus({ ...status, companion, trust })
  assert.deepEqual(httpsConfigurationBody('h.example', 'c.example', decoded), { hostname: 'h.example' })
  assert.deepEqual(httpsConfigurationBody('h.example', ' n.example ', decoded), { hostname: 'h.example', companionHostname: 'n.example' })
  assert.deepEqual(httpsConfigurationBody('h.example', '  ', decoded), { hostname: 'h.example', companionHostname: null })
  // Nothing saved and nothing typed: omitted, exactly the body an older page sends.
  assert.deepEqual(httpsConfigurationBody('h.example', '', decodeHttpsAutomationStatus(status)), { hostname: 'h.example' })
  assert.deepEqual(httpsConfigurationBody('h.example', '', null), { hostname: 'h.example' })
})

test('a transition’s new root comes from its generation, and a stable root has none', () => {
  assert.equal(transitionRootGeneration(null), null)
  assert.equal(transitionRootGeneration(trust as never), null)
  assert.equal(transitionRootGeneration({ ...trust, phase: 'staging', transitionGeneration: 2, downloadableGenerations: [1, 2] } as never), 2)
  assert.equal(transitionRootGeneration({ ...trust, phase: 'cleanup', downloadableGenerations: [1, 2] } as never), 2)
  // A download link carries the session context, since the browser sends no session header with it.
  assert.equal(rootCertificatePath(2), '/api/https/ca-certificate?generation=2&sessionContext=context-under-test')
})
