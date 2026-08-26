import assert from 'node:assert/strict'
import test from 'node:test'
import {
  codexAccountDetails,
  codexLoginIsExpired,
  codexRequestIsCurrent,
  decodeCodexAccount,
  decodeCodexDeviceLogin,
  decodeCodexLoginPoll,
  formatCodexExpiry,
} from './codexAuth.ts'

const expiresAt = '2026-08-26T01:02:03.000Z'

test('Codex account decoding retains only the non-secret account presentation fields', () => {
  const account = decodeCodexAccount({
    authenticated: true,
    accountType: 'chatgpt',
    email: 'schwi@example.test',
    planType: 'plus',
    usesCodexManagedCredentials: true,
    requiresOpenaiAuth: false,
    accessToken: 'must-not-be-decoded',
  })

  assert.deepEqual(codexAccountDetails(account), [
    { label: 'Account type', value: 'chatgpt' },
    { label: 'Email', value: 'schwi@example.test' },
    { label: 'Plan', value: 'plus' },
  ])
})

test('Codex account decoding accepts the unauthenticated nullable credential state', () => {
  const account = decodeCodexAccount({
    authenticated: false,
    accountType: null,
    email: null,
    planType: null,
    usesCodexManagedCredentials: null,
    requiresOpenaiAuth: true,
  })

  assert.equal(account.usesCodexManagedCredentials, null)
  assert.deepEqual(codexAccountDetails(account), [])
  assert.throws(() => decodeCodexAccount({
    ...account,
    usesCodexManagedCredentials: undefined,
  }))
})

test('Codex device login accepts a bounded HTTPS browser contract only', () => {
  const login = decodeCodexDeviceLogin({
    loginId: 'opaque-login-id',
    verificationUrl: 'https://auth.example.test/device',
    userCode: 'ABCD-EFGH',
    expiresAt,
    maxWaitSeconds: 25,
    pollIntervalSeconds: 2,
  })

  assert.equal(login.verificationUrl, 'https://auth.example.test/device')
  assert.equal(login.maxWaitSeconds, 25)
  assert.equal(formatCodexExpiry(login.expiresAt), '2026-08-26 01:02 UTC')
  assert.throws(() => decodeCodexDeviceLogin({ ...login, verificationUrl: 'http://auth.example.test/device' }))
  assert.throws(() => decodeCodexDeviceLogin({ ...login, maxWaitSeconds: 26 }))
})

test('Codex polling decoding recognizes only terminal and pending server states', () => {
  assert.deepEqual(decodeCodexLoginPoll({ status: 'pending', expiresAt }), {
    status: 'pending', expiresAt, error: null,
  })
  assert.deepEqual(decodeCodexLoginPoll({ status: 'failed', expiresAt, error: 'Not completed.' }), {
    status: 'failed', expiresAt, error: 'Not completed.',
  })
  assert.throws(() => decodeCodexLoginPoll({ status: 'expired', expiresAt }))
})

test('Codex login state helpers make expiry and stale completion checks deterministic', () => {
  assert.equal(codexLoginIsExpired(expiresAt, Date.parse(expiresAt) - 1), false)
  assert.equal(codexLoginIsExpired(expiresAt, Date.parse(expiresAt)), true)
  assert.equal(codexRequestIsCurrent(8, 8), true)
  assert.equal(codexRequestIsCurrent(8, 9), false)
})
