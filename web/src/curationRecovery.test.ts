import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { curationRetryPath, describeCurationFailures, maxCurationRequeueBatch, requeueFailedCuration } from './curationRecovery.ts'

test('curation requeue posts once to the encoded owner-scoped route and returns the acknowledged counts', async () => {
  let calls = 0, acknowledgements = 0
  const result = await requeueFailedCuration(async <T>(path: string, init?: RequestInit) => {
    calls++
    assert.equal(path, '/api/agents/agent%2Fwith%20space/memory-wiki/curation/retry')
    assert.equal(init?.method, 'POST')
    assert.equal(init?.body, undefined)
    return { requeued: 17, remainingFailed: 1 } as T
  }, 'agent/with space', () => acknowledgements++)
  assert.deepEqual(result, { requeued: 17, remainingFailed: 1 })
  assert.equal(calls, 1)
  assert.equal(acknowledgements, 1)
  assert.equal(curationRetryPath('a'), '/api/agents/a/memory-wiki/curation/retry')
})

test('curation requeue acknowledgement precedes result validation and is never replayed', async () => {
  for (const invalid of [null, {}, { requeued: 0, remainingFailed: 0 }, { requeued: maxCurationRequeueBatch + 1, remainingFailed: 0 },
    { requeued: 1.5, remainingFailed: 0 }, { requeued: 1, remainingFailed: -1 }, { requeued: '1', remainingFailed: 0 }]) {
    let calls = 0, acknowledgements = 0
    await assert.rejects(requeueFailedCuration(async <T>() => { calls++; return invalid as T }, 'agent-a',
      () => acknowledgements++), /acknowledged.*do not repeat automatically/)
    assert.equal(calls, 1)
    assert.equal(acknowledgements, 1)
  }
})

test('a rejected curation requeue (for example 409 nothing eligible) never claims acknowledgement', async () => {
  let calls = 0, acknowledgements = 0
  await assert.rejects(requeueFailedCuration(async <T>() => { calls++; throw new Error('No failed curation request is eligible for requeue.') as T },
    'agent-a', () => acknowledgements++), /eligible/)
  assert.equal(calls, 1)
  assert.equal(acknowledgements, 0)
})

test('failure categories are summarized without inventing a cause', () => {
  assert.equal(describeCurationFailures(undefined), '')
  assert.equal(describeCurationFailures([]), '')
  assert.equal(describeCurationFailures([{ error: 'provider_unavailable', count: 17 }, { error: null, count: 1 }]),
    '17 provider_unavailable · 1 unclassified')
})

test('the recovery control stays mounted outside the status read and posts only from its explicit action', () => {
  const app = readFileSync(new URL('./MemoryWikiPanel.tsx', import.meta.url), 'utf8')
  const control = readFileSync(new URL('./CurationRecoveryControl.tsx', import.meta.url), 'utf8')
  const mount = app.indexOf('<CurationRecoveryControl')
  const curation = app.indexOf('className="wiki-curation-status"')
  // Shown beside the failed count but mounted outside the gated maintenance
  // fragment, so an acknowledgement survives a failing status refresh.
  assert.ok(curation > 0 && curation < mount && mount < app.indexOf('{wikiMaintenance && <>', curation))
  assert.match(app.slice(mount, app.indexOf('/>', mount)), /onSettled=\{\(\) => setWikiMaintenanceRefresh\(\(value\) => value \+ 1\)\}/)
  assert.equal(control.match(/requeueFailedCuration\(/g)?.length, 1)
  assert.match(control, /onClick=\{\(\) => void recover\(\)\}/)
  assert.doesNotMatch(control, /useEffect\(/)
})
