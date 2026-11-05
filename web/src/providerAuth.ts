import { isRecord, isServerTrimmed } from './jsonValues.ts'
export type ProviderAccount = {
  authenticated: boolean
  /** False when nothing has been verified yet: not signed out, just unknown. */
  known: boolean
  /** A sign-in's outcome was never settled, so only a new sign-in can continue. */
  unresolved: boolean
  /** When the account was last checked. Reads answer from this and start nothing. */
  verifiedAt: string | null
  accountType: string | null
  displayIdentifier: string | null
  planType: string | null
}

type ProviderAuthenticationFlow = { flowKind: 'deviceCode'; userCode: string }
  | { flowKind: 'browserAuthorizationCode'; userCode: null }

export type ProviderAuthenticationChallenge = {
  loginId: string
  verificationUrl: string
  expiresAt: string
  maxWaitSeconds: number
  pollIntervalSeconds: number
} & ProviderAuthenticationFlow

type ProviderAuthenticationPoll = {
  status: 'pending' | 'succeeded' | 'failed'
  expiresAt: string
  error: string | null
}

export function decodeProviderAuthenticationCancellation(value: unknown): 'cancelled' | 'succeeded' | 'failed' {
  if (!isRecord(value) || (value.status !== 'cancelled' && value.status !== 'succeeded' && value.status !== 'failed')) {
    throw new Error('Provider authentication cancellation response was invalid.')
  }
  return value.status
}

export function decodeProviderAuthenticationExpiredCancellation(value: unknown): 'expired' {
  if (decodeProviderAuthenticationRetired(value) !== 'expired') {
    throw new Error('Provider authentication expiry response was invalid.')
  }
  return 'expired'
}

export function decodeProviderAuthenticationRetired(value: unknown): 'expired' | 'cancelled' {
  if (!isRecord(value) || (value.status !== 'expired' && value.status !== 'cancelled')) {
    throw new Error('Provider authentication retirement response was invalid.')
  }
  isoTimestamp(value.expiresAt, 'login expiry')
  return value.status
}

export const maxProviderAuthorizationCodeLength = 4_096

export function validateProviderAuthorizationCode(value: string): string | null {
  if (value.length === 0) return 'Enter the full authorization code.'
  if (value.length > maxProviderAuthorizationCodeLength) return `Authorization codes must be at most ${maxProviderAuthorizationCodeLength.toLocaleString('en-US')} characters.`
  if (!isServerTrimmed(value) || /[\u0000-\u001f\u007f-\u009f]/.test(value)) {
    return 'Paste the authorization code as one line without surrounding whitespace or control characters.'
  }
  if (/[\uD800-\uDFFF]/u.test(value)) return 'The authorization code contains invalid text. Paste the full code from the provider again.'
  return null
}


// Plugin-neutral server bounds (ProviderResultContract): presentation fields, login IDs and
// user codes up to 1,024 UTF-16 units; verification URLs up to 4,096.
const maxPresentationFieldLength = 1_024
const maxVerificationUrlLength = 4_096
const dateTimeOffsetWirePattern = /^([0-9]{4})-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):([0-5][0-9]):([0-5][0-9])(?:\.([0-9]{1,7}))?(Z|([+-])([0-9]{2}):([0-9]{2}))$/
const gregorianMonthDays = [31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31] as const

// DateTimeOffset preserves up to seven fractional digits. ECMAScript's
// standardized Date format uses milliseconds; normalize only the duration /
// presentation copy, retaining the original validated timestamp in the DTO.
function timestampForMilliseconds(timestamp: string): string {
  return timestamp.replace(/\.([0-9]{1,7})(Z|[+-][0-9]{2}:[0-9]{2})$/, (_match, fraction: string, zone: string) =>
    `.${fraction.padEnd(3, '0').slice(0, 3)}${zone}`)
}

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

function boundedInteger(value: unknown, label: string, minimum: number, maximum: number): number {
  if (!Number.isInteger(value) || (value as number) < minimum || (value as number) > maximum) {
    throw new Error(`Provider ${label} response was invalid.`)
  }
  return value as number
}

function isoTimestamp(value: unknown, label: string): string {
  const timestamp = boundedString(value, label, 100)
  const parts = dateTimeOffsetWirePattern.exec(timestamp)
  if (!parts || parts[0] !== timestamp) throw new Error(`Provider ${label} response was invalid.`)
  const year = Number(parts[1]), month = Number(parts[2]), day = Number(parts[3])
  const leapYear = year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0)
  const monthDays = month === 2 && leapYear ? 29 : gregorianMonthDays[month - 1]!
  const offsetHours = parts[8] === 'Z' ? 0 : Number(parts[10])
  const offsetMinutes = parts[8] === 'Z' ? 0 : Number(parts[11])
  if (year === 0 || day > monthDays || offsetHours > 14 || offsetMinutes > 59 || (offsetHours === 14 && offsetMinutes !== 0)) {
    throw new Error(`Provider ${label} response was invalid.`)
  }
  const milliseconds = Date.parse(timestampForMilliseconds(timestamp))
  const utcYear = new Date(milliseconds).getUTCFullYear()
  // DateTimeOffset constrains the local date and its UTC instant to years
  // 0001..9999, including offset crossings at either endpoint.
  if (!Number.isFinite(milliseconds) || utcYear < 1 || utcYear > 9999) throw new Error(`Provider ${label} response was invalid.`)
  return timestamp
}

export function decodeProviderAccount(value: unknown): ProviderAccount {
  if (!isRecord(value) || typeof value.authenticated !== 'boolean') {
    throw new Error('Provider account response was invalid.')
  }
  return {
    authenticated: value.authenticated,
    // Providers without last-known state answer with neither field: what they report is current.
    known: value.known !== false,
    unresolved: value.unresolved === true,
    verifiedAt: typeof value.verifiedAt === 'string' ? value.verifiedAt : null,
    accountType: nullableBoundedString(value.accountType, 'account type', maxPresentationFieldLength),
    displayIdentifier: nullableBoundedString(value.displayIdentifier, 'display identifier', maxPresentationFieldLength),
    planType: nullableBoundedString(value.planType, 'plan type', maxPresentationFieldLength),
  }
}

export function decodeProviderAuthenticationChallenge(value: unknown): ProviderAuthenticationChallenge {
  if (!isRecord(value)) throw new Error('Provider authentication challenge response was invalid.')
  const flowKind = value.flowKind
  if (flowKind !== 'deviceCode' && flowKind !== 'browserAuthorizationCode') {
    throw new Error('Provider authentication flow response was invalid.')
  }
  const flow: ProviderAuthenticationFlow | null = flowKind === 'deviceCode'
    ? { flowKind, userCode: boundedString(value.userCode, 'user code', maxPresentationFieldLength) }
    : value.userCode === null ? { flowKind, userCode: null }
      : null
  if (!flow) throw new Error('Provider authentication user code response was invalid.')
  const verificationUrl = boundedString(value.verificationUrl, 'verification URL', maxVerificationUrlLength)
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
    loginId: boundedString(value.loginId, 'login session', maxPresentationFieldLength),
    verificationUrl: parsedUrl.href,
    ...flow,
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
  const date = new Date(Date.parse(timestampForMilliseconds(expiresAt)))
  if (!Number.isFinite(date.getTime())) return 'Unknown expiry'
  return `${date.toISOString().slice(0, 16).replace('T', ' ')} UTC`
}

export function providerAuthenticationIsExpired(expiresAt: string, nowMilliseconds: number): boolean {
  const expiry = Date.parse(timestampForMilliseconds(expiresAt))
  return !Number.isFinite(expiry) || expiry <= nowMilliseconds
}

export function providerAuthenticationRequestIsCurrent(
  requestGeneration: number,
  currentGeneration: number,
): boolean {
  return requestGeneration === currentGeneration
}
