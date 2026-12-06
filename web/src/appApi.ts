import { sessionTransport, type SessionBinding, type SessionRequestInit } from './sessionTransport.ts'
import { sortByTimestampThenId } from './timestampOrder.ts'

export class ApiError extends Error {
  readonly status: number
  readonly code: string | null
  readonly details: unknown

  constructor(
    message: string,
    status: number,
    code: string | null = null,
    details: unknown = null,
  ) {
    super(message)
    this.status = status
    this.code = code
    this.details = details
  }
}

/** A successful HTTP response arrived, but its body could not be read. This is
 * separate from ApiError (a non-2xx rejection) and from losing the fetch itself.
 * Only the operation owner can interpret the acknowledgement's business effect. */
export type ApiResponseAcknowledgement = Readonly<{ status: number; location: string | null }>

export class AcknowledgedResponseError extends Error {
  readonly status: number
  readonly location: string | null

  constructor(status: number, cause: unknown, location: string | null = null) {
    super('The server acknowledged the request, but its response could not be read.', { cause })
    this.name = 'AcknowledgedResponseError'
    this.status = status
    this.location = location
  }
}

export async function api<T>(path: string, init?: SessionRequestInit, onAcknowledged?: (receipt: ApiResponseAcknowledgement) => void,
  binding?: SessionBinding): Promise<T> {
  return sessionTransport.exchange<T>(path, init ?? {}, async (response) => {
    if (!response.ok) {
      let detail = `${response.status} ${response.statusText}`
      let code: string | null = null
      let details: unknown = null
      try {
        const body = (await response.json()) as { error?: unknown; code?: unknown }
        details = body
        if (typeof body.error === 'string') detail = body.error
        if (typeof body.code === 'string') code = body.code
      } catch {
        // Keep the HTTP status when the response has no JSON body.
      }
      throw new ApiError(detail, response.status, code, details)
    }
    // Local, nonthrowing receipt bookkeeping only: 2xx acknowledges the HTTP
    // request, not parsed configuration, certificate readiness or another effect.
    onAcknowledged?.({ status: response.status, location: response.headers.get('Location') })
    if (response.status === 204) return undefined as T
    try {
      // 202 says the work was accepted and continues; the server sends it with no body where there is nothing to report
      // yet (account deletion, a reset request, a fenced provider removal). An empty 202 is that answer, not a lost one.
      if (response.status === 202) {
        const text = await response.text()
        return (text.length === 0 ? undefined : JSON.parse(text)) as T
      }
      return await response.json() as T
    } catch (cause) {
      throw new AcknowledgedResponseError(response.status, cause, response.headers.get('Location'))
    }
  }, binding)
}

type RequestIdCrypto = { randomUUID?: () => string; getRandomValues?: (array: Uint8Array<ArrayBuffer>) => Uint8Array<ArrayBuffer> }

/** A client-generated idempotency key (UUID v4). randomUUID exists only in secure
 * contexts; the plain-HTTP LAN deployment uses getRandomValues, which every supported
 * browser exposes in any context. Neither being present is an unsupported runtime.
 */
export function createRequestId(crypto: RequestIdCrypto | null | undefined = globalThis.crypto): string {
  if (typeof crypto?.randomUUID === 'function') return crypto.randomUUID()
  if (typeof crypto?.getRandomValues !== 'function')
    throw new Error('This browser cannot generate request identities (Web Crypto is unavailable).')
  const bytes = crypto.getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6]! & 0x0f) | 0x40
  bytes[8] = (bytes[8]! & 0x3f) | 0x80
  const hex = Array.from(bytes, (byte) => byte.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

/** A failure's own message (an ApiError carries the server's), or `fallback` for any other rejection. */
export const failureText = (failure: unknown, fallback: string): string => failure instanceof Error ? failure.message : fallback

export const jsonRequest = (body: unknown, method = 'POST'): RequestInit => ({
  method,
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body),
})

export function providerAuthenticationFailureMessage(
  providerName: string,
  error: unknown,
): string {
  if (error instanceof ApiError) {
    if (error.status === 429) {
      return `${providerName} sign-in is busy. Please try again shortly.`
    }
    if (error.status === 503) {
      return `${providerName} authentication is temporarily unavailable. Please retry.`
    }
  }
  return `${providerName} sign-in could not be started. Please retry.`
}

export function mergeOrdered<T extends { id: string; createdAt: string }>(
  current: T[],
  updates: T[],
): T[] {
  const merged = new Map(current.map((item) => [item.id, item]))
  for (const item of updates) merged.set(item.id, item)
  return sortByTimestampThenId(merged.values(), (item) => item.createdAt, (item) => item.id)
}
