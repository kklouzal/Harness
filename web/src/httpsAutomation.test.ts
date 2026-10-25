import assert from 'node:assert/strict'
import test from 'node:test'
import { AcknowledgedResponseError, api, ApiError } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { decodeHttpsAutomationStatus } from './httpsAutomation.ts'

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
