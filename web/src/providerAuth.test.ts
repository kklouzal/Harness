import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeProviderAccount,
  decodeProviderAuthenticationChallenge,
  decodeProviderAuthenticationCancellation,
  decodeProviderAuthenticationExpiredCancellation,
  decodeProviderAuthenticationRetired,
  decodeProviderAuthenticationPoll,
  formatProviderAuthenticationExpiry,
  providerAccountDetails,
  providerAuthenticationIsExpired,
  providerAuthenticationRequestIsCurrent,
  maxProviderAuthorizationCodeLength,
  validateProviderAuthorizationCode,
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

test('a last-known account keeps its freshness, and unknown is not signed out', () => {
  const unknown = decodeProviderAccount({
    authenticated: false, known: false, unresolved: false, accountType: null, displayIdentifier: null, planType: null, verifiedAt: null, runtimeState: 'stopped',
  })
  assert.equal(unknown.known, false)
  assert.equal(unknown.authenticated, false)
  assert.equal(unknown.verifiedAt, null)

  const verifiedAt = '2026-11-05T12:00:00.000Z'
  const known = decodeProviderAccount({
    authenticated: true, known: true, unresolved: true, accountType: 'chatgpt', displayIdentifier: null, planType: null, verifiedAt, runtimeState: 'ready',
  })
  assert.equal(known.known, true)
  assert.equal(known.unresolved, true)
  assert.equal(known.verifiedAt, verifiedAt)

  // A provider with no last-known state reports the present.
  assert.equal(decodeProviderAccount({ authenticated: false, accountType: null, displayIdentifier: null, planType: null }).known, true)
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
    flowKind: 'deviceCode',
    loginId: 'opaque-login-id',
    verificationUrl: 'https://auth.example.test/device',
    userCode: 'ABCD-EFGH',
    expiresAt,
    maxWaitSeconds: 25,
    pollIntervalSeconds: 2,
  })

  assert.equal(challenge.verificationUrl, 'https://auth.example.test/device')
  assert.equal(challenge.maxWaitSeconds, 25)
  assert.equal(challenge.flowKind, 'deviceCode')
  assert.equal(formatProviderAuthenticationExpiry(challenge.expiresAt), '2026-08-26 01:02 UTC')
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, verificationUrl: 'http://auth.example.test/device' }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, maxWaitSeconds: 26 }))
})

test('browser authorization challenges carry no device code and reject unknown or mixed flow contracts', () => {
  const challenge = { loginId: 'opaque-login-id', verificationUrl: 'https://auth.example.test/authorize',
    userCode: null, expiresAt, maxWaitSeconds: 25, pollIntervalSeconds: 2, flowKind: 'browserAuthorizationCode' }
  assert.deepEqual(decodeProviderAuthenticationChallenge(challenge), challenge)
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, userCode: 'not-a-device-code' }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, flowKind: 'deviceCode' }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, flowKind: 'externalToken' }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, flowKind: null }))
  const { flowKind, ...missingFlow } = challenge
  assert.equal(flowKind, 'browserAuthorizationCode')
  assert.throws(() => decodeProviderAuthenticationChallenge(missingFlow))
})

test('authorization code validation bounds the full literal without guessing a provider format', () => {
  for (const code of ['opaque-code#owned-state', 'a-native-provider-code-without-a-hash', '\ufeffcode', 'valid-\u{1F600}', 'x'.repeat(maxProviderAuthorizationCodeLength)]) {
    assert.equal(validateProviderAuthorizationCode(code), null)
  }
  for (const code of ['', ' code#state', 'code#state ', 'code\nstate', 'code\rstate', 'code\tstate', 'code\u0000state', 'code\u007fstate', 'code\u0085state', '\uD800', '\uDC00', 'x'.repeat(maxProviderAuthorizationCodeLength + 1)]) {
    assert.notEqual(validateProviderAuthorizationCode(code), null)
  }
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

test('provider authentication cancellation accepts only acknowledged terminal states', () => {
  for (const status of ['cancelled', 'succeeded', 'failed']) {
    assert.equal(decodeProviderAuthenticationCancellation({ status, accessToken: 'must-not-be-decoded' }), status)
  }
  for (const value of [null, {}, { status: 'pending' }, { status: 'cancelled ' }, { cancelled: true }]) {
    assert.throws(() => decodeProviderAuthenticationCancellation(value))
  }
})

test('expired cancellation requires explicit terminal identity and bounded valid expiry metadata', () => {
  assert.equal(decodeProviderAuthenticationExpiredCancellation({ status: 'expired', expiresAt }), 'expired')
  for (const value of [null, {}, { status: 'expired' }, { status: 'expired', expiresAt: 'invalid' }, { status: 'cancelled', expiresAt }, { status: 'failed', expiresAt }]) {
    assert.throws(() => decodeProviderAuthenticationExpiredCancellation(value))
  }
})

test('retired poll and code submissions require explicit terminal states with valid expiry metadata', () => {
  for (const status of ['expired', 'cancelled']) {
    assert.equal(decodeProviderAuthenticationRetired({ status, expiresAt }), status)
  }
  assert.throws(() => decodeProviderAuthenticationExpiredCancellation({ status: 'cancelled', expiresAt }))
  for (const value of [{ status: 'pending', expiresAt }, { status: 'failed', expiresAt }, { status: 'expired' },
    { status: 'cancelled', expiresAt: '1' }, { status: 'cancelled', expiresAt: '2026-02-30T00:00:00Z' }]) {
    assert.throws(() => decodeProviderAuthenticationRetired(value))
  }
})

test('authentication timestamps preserve valid Gregorian offset and fractional DateTimeOffset wire forms', () => {
  const valid = [
    '0001-01-01T00:00:00Z', '0001-01-01T14:00:00+14:00',
    '9999-12-31T23:59:59.9999999Z', '9999-12-31T09:59:59.9999999-14:00',
    '1600-02-29T00:00:00Z', '2000-02-29T00:00:00Z', '2024-02-29T12:34:56+05:45',
    ...Array.from({ length: 7 }, (_, index) => `2026-01-01T12:34:56.${'1234567'.slice(0, index + 1)}Z`),
    ...['Z', '+00:00', '-00:00', '+14:00', '-14:00', '+05:45', '-03:30'].map((zone) => `2026-01-01T12:34:56${zone}`),
  ]
  for (const timestamp of valid) {
    const challenge = decodeProviderAuthenticationChallenge({ flowKind: 'deviceCode', loginId: 'login', userCode: 'CODE',
      verificationUrl: 'https://auth.example/device', expiresAt: timestamp, maxWaitSeconds: 0, pollIntervalSeconds: 1 })
    assert.equal(challenge.expiresAt, timestamp)
    assert.equal(decodeProviderAuthenticationPoll({ status: 'pending', expiresAt: timestamp }).expiresAt, timestamp)
    assert.equal(decodeProviderAuthenticationExpiredCancellation({ status: 'expired', expiresAt: timestamp }), 'expired')
  }
  const timestamp = '2026-03-01T00:00:00.1234567+05:45'
  const milliseconds = Date.UTC(2026, 1, 28, 18, 15, 0, 123)
  assert.equal(formatProviderAuthenticationExpiry(timestamp), '2026-02-28 18:15 UTC')
  assert.equal(providerAuthenticationIsExpired(timestamp, milliseconds - 1), false)
  assert.equal(providerAuthenticationIsExpired(timestamp, milliseconds), true)
})

test('authentication timestamp boundaries reject permissive Date parsing and invalid calendar or offset values', () => {
  const invalid = [
    '1', '2026-02-30T00:00:00Z', '2026-01-01T00:00:00', '2026-01-01',
    '1900-02-29T00:00:00Z', '2026-04-31T00:00:00Z', '0000-01-01T00:00:00Z',
    '0001-01-01T00:00:00+14:00', '9999-12-31T23:59:59-00:01',
    '2026-01-01T00:00:00+14:01', '2026-01-01T00:00:00-14:01', '2026-01-01T00:00:00+15:00',
    '2026-01-01T00:00:00+00:60', '2026-01-01T00:00:00+0000',
    '2026-13-01T00:00:00Z', '2026-01-00T00:00:00Z', '2026-01-01T24:00:00Z',
    '2026-01-01T00:60:00Z', '2026-01-01T00:00:60Z',
    '2026-01-01T00:00:00.12345678Z', '2026-01-01T00:00:00.Z',
    '2026-01-01t00:00:00Z', '2026-01-01T00:00:00z', '2026-01-01T00:00:00Z\n', '2026-01-01T00:00:00Z ',
  ]
  for (const timestamp of invalid) {
    assert.throws(() => decodeProviderAuthenticationChallenge({ flowKind: 'deviceCode', loginId: 'login', userCode: 'CODE',
      verificationUrl: 'https://auth.example/device', expiresAt: timestamp, maxWaitSeconds: 0, pollIntervalSeconds: 1 }), timestamp)
    assert.throws(() => decodeProviderAuthenticationPoll({ status: 'pending', expiresAt: timestamp }), timestamp)
    assert.throws(() => decodeProviderAuthenticationExpiredCancellation({ status: 'expired', expiresAt: timestamp }), timestamp)
  }
})

test('authentication calendar bounds match the independent Date calendar over a full Gregorian cycle', () => {
  // Gregorian leap rules repeat every 400 years. The built-in Date calendar
  // supplies the oracle independently of the decoder's month table/formula.
  for (let year = 1600; year < 2000; year++) {
    for (let month = 1; month <= 12; month++) {
      const lastDay = new Date(Date.UTC(year, month, 0)).getUTCDate()
      const timestamp = (day: number) => `${year}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}T00:00:00Z`
      assert.equal(decodeProviderAuthenticationPoll({ status: 'pending', expiresAt: timestamp(lastDay) }).expiresAt, timestamp(lastDay))
      assert.throws(() => decodeProviderAuthenticationPoll({ status: 'pending', expiresAt: timestamp(lastDay + 1) }))
    }
  }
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
    flowKind: 'deviceCode',
    loginId: long(1024), userCode: long(1024), expiresAt, maxWaitSeconds: 25, pollIntervalSeconds: 2,
    verificationUrl: `https://auth.example/device?code=${long(4096 - 'https://auth.example/device?code='.length)}`,
  }
  assert.equal(decodeProviderAuthenticationChallenge(challenge).userCode.length, 1024)
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, userCode: long(1025) }))
  assert.throws(() => decodeProviderAuthenticationChallenge({ ...challenge, verificationUrl: `${challenge.verificationUrl}x` }))
})
