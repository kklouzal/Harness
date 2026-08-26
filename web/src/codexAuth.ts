export type CodexAccount = {
  authenticated: boolean
  accountType: string | null
  email: string | null
  planType: string | null
  usesCodexManagedCredentials: boolean | null
  requiresOpenaiAuth: boolean
}

export type CodexDeviceLogin = {
  loginId: string
  verificationUrl: string
  userCode: string
  expiresAt: string
  maxWaitSeconds: number
  pollIntervalSeconds: number
}

export type CodexLoginPoll = {
  status: 'pending' | 'succeeded' | 'failed'
  expiresAt: string
  error: string | null
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)

function boundedString(value: unknown, label: string, maximum: number): string {
  if (typeof value !== 'string' || value.length === 0 || value.length > maximum) {
    throw new Error(`Codex ${label} response was invalid.`)
  }
  return value
}

function nullableBoundedString(value: unknown, label: string, maximum: number): string | null {
  if (value === null || value === undefined) return null
  return boundedString(value, label, maximum)
}

function boundedInteger(value: unknown, label: string, minimum: number, maximum: number): number {
  if (!Number.isInteger(value) || (value as number) < minimum || (value as number) > maximum) {
    throw new Error(`Codex ${label} response was invalid.`)
  }
  return value as number
}

function isoTimestamp(value: unknown, label: string): string {
  const timestamp = boundedString(value, label, 100)
  const milliseconds = Date.parse(timestamp)
  if (!Number.isFinite(milliseconds)) throw new Error(`Codex ${label} response was invalid.`)
  return new Date(milliseconds).toISOString()
}

export function decodeCodexAccount(value: unknown): CodexAccount {
  if (!isRecord(value) || typeof value.authenticated !== 'boolean'
    || (value.usesCodexManagedCredentials !== null
      && typeof value.usesCodexManagedCredentials !== 'boolean')
    || typeof value.requiresOpenaiAuth !== 'boolean') {
    throw new Error('Codex account response was invalid.')
  }
  return {
    authenticated: value.authenticated,
    accountType: nullableBoundedString(value.accountType, 'account type', 100),
    email: nullableBoundedString(value.email, 'email', 320),
    planType: nullableBoundedString(value.planType, 'plan type', 100),
    usesCodexManagedCredentials: value.usesCodexManagedCredentials,
    requiresOpenaiAuth: value.requiresOpenaiAuth,
  }
}

export function decodeCodexDeviceLogin(value: unknown): CodexDeviceLogin {
  if (!isRecord(value)) throw new Error('Codex device login response was invalid.')
  const verificationUrl = boundedString(value.verificationUrl, 'verification URL', 2048)
  let parsedUrl: URL
  try {
    parsedUrl = new URL(verificationUrl)
  } catch {
    throw new Error('Codex verification URL response was invalid.')
  }
  if (parsedUrl.protocol !== 'https:' || parsedUrl.username || parsedUrl.password) {
    throw new Error('Codex verification URL response was invalid.')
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

export function decodeCodexLoginPoll(value: unknown): CodexLoginPoll {
  if (!isRecord(value)
    || (value.status !== 'pending' && value.status !== 'succeeded' && value.status !== 'failed')) {
    throw new Error('Codex login status response was invalid.')
  }
  return {
    status: value.status,
    expiresAt: isoTimestamp(value.expiresAt, 'login expiry'),
    error: value.status === 'failed'
      ? nullableBoundedString(value.error, 'login error', 500)
      : null,
  }
}

export function codexAccountDetails(account: CodexAccount): Array<{ label: string; value: string }> {
  if (!account.authenticated) return []
  return [
    { label: 'Account type', value: account.accountType },
    { label: 'Email', value: account.email },
    { label: 'Plan', value: account.planType },
  ].filter((item): item is { label: string; value: string } => item.value !== null)
}

export function formatCodexExpiry(expiresAt: string): string {
  const date = new Date(expiresAt)
  if (!Number.isFinite(date.getTime())) return 'Unknown expiry'
  return `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`
}

export function codexLoginIsExpired(expiresAt: string, nowMilliseconds: number): boolean {
  const expiry = Date.parse(expiresAt)
  return !Number.isFinite(expiry) || expiry <= nowMilliseconds
}

export function codexRequestIsCurrent(requestGeneration: number, currentGeneration: number): boolean {
  return requestGeneration === currentGeneration
}
