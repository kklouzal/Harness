export type ProviderAccount = {
  authenticated: boolean
  accountType: string | null
  displayIdentifier: string | null
  planType: string | null
  usesManagedCredentials: boolean | null
  requiresProviderAuthentication: boolean | null
}

export type ProviderAuthenticationChallenge = {
  loginId: string
  verificationUrl: string
  userCode: string
  expiresAt: string
  maxWaitSeconds: number
  pollIntervalSeconds: number
}

export type ProviderAuthenticationPoll = {
  status: 'pending' | 'succeeded' | 'failed'
  expiresAt: string
  error: string | null
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)

function boundedString(value: unknown, label: string, maximum: number): string {
  if (typeof value !== 'string' || value.length === 0 || value.length > maximum) {
    throw new Error(`Provider ${label} response was invalid.`)
  }
  return value
}

function nullableBoundedString(value: unknown, label: string, maximum: number): string | null {
  if (value === null || value === undefined) return null
  return boundedString(value, label, maximum)
}

function nullableBoolean(value: unknown, label: string): boolean | null {
  if (value === null || value === undefined) return null
  if (typeof value !== 'boolean') throw new Error(`Provider ${label} response was invalid.`)
  return value
}

function boundedInteger(value: unknown, label: string, minimum: number, maximum: number): number {
  if (!Number.isInteger(value) || (value as number) < minimum || (value as number) > maximum) {
    throw new Error(`Provider ${label} response was invalid.`)
  }
  return value as number
}

function isoTimestamp(value: unknown, label: string): string {
  const timestamp = boundedString(value, label, 100)
  const milliseconds = Date.parse(timestamp)
  if (!Number.isFinite(milliseconds)) throw new Error(`Provider ${label} response was invalid.`)
  return new Date(milliseconds).toISOString()
}

export function decodeProviderAccount(value: unknown): ProviderAccount {
  if (!isRecord(value) || typeof value.authenticated !== 'boolean') {
    throw new Error('Provider account response was invalid.')
  }
  return {
    authenticated: value.authenticated,
    accountType: nullableBoundedString(value.accountType, 'account type', 100),
    displayIdentifier: nullableBoundedString(value.displayIdentifier, 'display identifier', 500),
    planType: nullableBoundedString(value.planType, 'plan type', 100),
    usesManagedCredentials: nullableBoolean(value.usesManagedCredentials, 'managed credential state'),
    requiresProviderAuthentication: nullableBoolean(
      value.requiresProviderAuthentication,
      'authentication requirement',
    ),
  }
}

export function decodeProviderAuthenticationChallenge(value: unknown): ProviderAuthenticationChallenge {
  if (!isRecord(value)) throw new Error('Provider authentication challenge response was invalid.')
  const verificationUrl = boundedString(value.verificationUrl, 'verification URL', 2048)
  let parsedUrl: URL
  try {
    parsedUrl = new URL(verificationUrl)
  } catch {
    throw new Error('Provider verification URL response was invalid.')
  }
  if (parsedUrl.protocol !== 'https:' || parsedUrl.username || parsedUrl.password) {
    throw new Error('Provider verification URL response was invalid.')
  }
  return {
    loginId: boundedString(value.loginId, 'login session', 256),
    verificationUrl: parsedUrl.href,
    userCode: boundedString(value.userCode, 'user code', 128),
    expiresAt: isoTimestamp(value.expiresAt, 'login expiry'),
    maxWaitSeconds: boundedInteger(value.maxWaitSeconds, 'maximum poll wait', 0, 25),
    pollIntervalSeconds: boundedInteger(value.pollIntervalSeconds, 'poll interval', 1, 60),
  }
}

export function decodeProviderAuthenticationPoll(value: unknown): ProviderAuthenticationPoll {
  if (!isRecord(value)
    || (value.status !== 'pending' && value.status !== 'succeeded' && value.status !== 'failed')) {
    throw new Error('Provider authentication status response was invalid.')
  }
  return {
    status: value.status,
    expiresAt: isoTimestamp(value.expiresAt, 'login expiry'),
    error: value.status === 'failed'
      ? nullableBoundedString(value.error, 'login error', 500)
      : null,
  }
}

export function providerAccountDetails(account: ProviderAccount): Array<{ label: string; value: string }> {
  if (!account.authenticated) return []
  return [
    { label: 'Account type', value: account.accountType },
    { label: 'Account', value: account.displayIdentifier },
    { label: 'Plan', value: account.planType },
  ].filter((item): item is { label: string; value: string } => item.value !== null)
}

export function formatProviderAuthenticationExpiry(expiresAt: string): string {
  const date = new Date(expiresAt)
  if (!Number.isFinite(date.getTime())) return 'Unknown expiry'
  return `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`
}

export function providerAuthenticationIsExpired(expiresAt: string, nowMilliseconds: number): boolean {
  const expiry = Date.parse(expiresAt)
  return !Number.isFinite(expiry) || expiry <= nowMilliseconds
}

export function providerAuthenticationRequestIsCurrent(
  requestGeneration: number,
  currentGeneration: number,
): boolean {
  return requestGeneration === currentGeneration
}
