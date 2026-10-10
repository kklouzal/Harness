import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeProviderAccount,
  decodeProviderAuthenticationChallenge,
  decodeProviderAuthenticationPoll,
  formatProviderAuthenticationExpiry,
  providerAccountDetails,
  providerAuthenticationIsExpired,
  providerAuthenticationRequestIsCurrent,
} from './providerAuth.ts'

const expiresAt = '2026-08-26T01:02:03.000Z'

test('provider account decoding retains only non-secret presentation fields', () => {
  const account = decodeProviderAccount({
    authenticated: true,
    accountType: 'subscription',
    displayIdentifier: 'user@example.test',
    planType: 'plus',
    usesManagedCredentials: true,
    requiresProviderAuthentication: false,
    accessToken: 'must-not-be-decoded',
  })

  assert.deepEqual(providerAccountDetails(account), [
    { label: 'Account type', value: 'subscription' },
    { label: 'Account', value: 'user@example.test' },
    { label: 'Plan', value: 'plus' },
  ])
})

test('provider account decoding accepts nullable capability detail', () => {
  const account = decodeProviderAccount({
    authenticated: false,
    accountType: null,
    displayIdentifier: null,
    planType: null,
  })

  assert.deepEqual(providerAccountDetails(account), [])
  assert.equal('usesManagedCredentials' in account, false)
  assert.equal('requiresProviderAuthentication' in account, false)
})

test('provider authentication challenge accepts a bounded HTTPS browser contract only', () => {
  const challenge = decodeProviderAuthenticationChallenge({
    loginId: 'opaque-login-id',
    verificationUrl: 'https://auth.example.test/device',
    userCode: 'ABCD-EFGH',
    expiresAt,
    maxWaitSeconds: 25,
    pollIntervalSeconds: 2,
  })

  assert.equal(challenge.verificationUrl, 'https://auth.example.test/device')
  assert.equal(challenge.maxWaitSeconds, 25)
  assert.equal(formatProviderAuthenticationExpiry(challenge.expiresAt), '2026-08-26 01:02 UTC')
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, verificationUrl: 'http://auth.example.test/device' }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, maxWaitSeconds: 26 }))
})

test('provider authentication polling recognizes only terminal and pending states', () => {
  assert.deepEqual(decodeProviderAuthenticationPoll({ status: 'pending', expiresAt }), {
    status: 'pending', expiresAt, error: null,
  })
  assert.deepEqual(decodeProviderAuthenticationPoll({ status: 'failed', expiresAt, error: 'Not completed.' }), {
    status: 'failed', expiresAt, error: 'Not completed.',
  })
  assert.throws(() => decodeProviderAuthenticationPoll({ status: 'expired', expiresAt }))
})

test('provider authentication helpers make expiry and stale completion checks deterministic', () => {
  assert.equal(providerAuthenticationIsExpired(expiresAt, Date.parse(expiresAt) - 1), false)
  assert.equal(providerAuthenticationIsExpired(expiresAt, Date.parse(expiresAt)), true)
  assert.equal(providerAuthenticationRequestIsCurrent(8, 8), true)
  assert.equal(providerAuthenticationRequestIsCurrent(8, 9), false)
})

test('provider authentication decoding accepts the server contract bounds and rejects beyond them', () => {
  // ProviderResultContract: presentation fields/login IDs/user codes <= 1,024; URL <= 4,096.
  const long = (length: number) => 'x'.repeat(length)
  const account = decodeProviderAccount({ authenticated: true, accountType: long(1024), displayIdentifier: long(1024), planType: long(1024) })
  assert.equal(account.displayIdentifier?.length, 1024)
  assert.throws(() => decodeProviderAccount({ authenticated: true, accountType: null, displayIdentifier: long(1025), planType: null }))
  const challenge = {
    loginId: long(1024), userCode: long(1024), expiresAt, maxWaitSeconds: 25, pollIntervalSeconds: 2,
    verificationUrl: `https://auth.example/device?code=${long(4096 - 'https://auth.example/device?code='.length)}`,
  }
  assert.equal(decodeProviderAuthenticationChallenge(challenge).userCode.length, 1024)
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, userCode: long(1025) }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, verificationUrl: `${challenge.verificationUrl}x` }))
})
