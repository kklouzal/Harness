// Write-only static HTTP credentials, shared by the MCP server form and the HTTP provider form: the bounds both
// servers enforce (McpStaticCredential and the provider credential contract) and the static-header checks. The
// servers validate again and stay authoritative; these checks only spare a refused save.

/** What a form submits for a saved credential; on create, keep and remove both mean none. */
export type CredentialAction = 'keep' | 'replace' | 'remove'
export type CredentialHeaderDraft = { name: string; value: string }

/** RFC 9110 field-name token. */
export const HEADER_NAME_PATTERN = /^[!#$%&'*+.^_`|~0-9A-Za-z-]+$/
const MAX_CREDENTIAL_HEADERS = 32
export const MAX_CREDENTIAL_HEADER_NAME = 128
export const MAX_CREDENTIAL_HEADER_VALUE = 8_192
export const MAX_CREDENTIAL_TOKEN = 16_384
/** Tokens, client IDs and client secrets: visible ASCII without spaces. */
export const VISIBLE_ASCII = /^[\x21-\x7e]+$/
/** Header values: printable ASCII; the servers also refuse surrounding spaces. */
const PRINTABLE_ASCII = /^[\x20-\x7e]+$/
/** Headers an HTTP client sets itself (lower case); a credential cannot configure them. */
export const TRANSPORT_HEADERS: readonly string[] = ['host', 'content-length', 'content-type', 'content-encoding', 'accept', 'accept-encoding',
  'connection', 'transfer-encoding', 'upgrade', 'te', 'trailer', 'keep-alive', 'proxy-authorization', 'proxy-connection', 'expect',
  // Content headers .NET keeps on the request body, which the servers refuse as well.
  'allow', 'content-language', 'content-location', 'content-disposition', 'content-range', 'content-md5', 'expires', 'last-modified']

export const emptyCredentialHeaders = (): CredentialHeaderDraft[] => [{ name: '', value: '' }]

/** The first problem of a static-header list, or undefined. `isReserved` gets the lower-case name; `setter` names who sets it. */
export function credentialHeadersError(headers: readonly CredentialHeaderDraft[], isReserved: (name: string) => boolean, setter: string): string | undefined {
  if (headers.length === 0) return 'Add at least one header.'
  if (headers.length > MAX_CREDENTIAL_HEADERS) return `At most ${MAX_CREDENTIAL_HEADERS} headers can be sent.`
  const names = new Set<string>()
  for (const header of headers) {
    const name = header.name.trim()
    const key = name.toLowerCase()
    if (!HEADER_NAME_PATTERN.test(name) || name.length > MAX_CREDENTIAL_HEADER_NAME)
      return `Header names use letters, digits and - (for example X-Api-Key), up to ${MAX_CREDENTIAL_HEADER_NAME} characters.`
    if (isReserved(key)) return `${setter} sets the ${name} header itself; it cannot be configured.`
    if (names.has(key)) return `The header ${name} is listed twice.`
    names.add(key)
    if (header.value.length === 0 || header.value.length > MAX_CREDENTIAL_HEADER_VALUE || !PRINTABLE_ASCII.test(header.value)
        || header.value !== header.value.trim())
      return `Enter a value for ${name} of 1–${MAX_CREDENTIAL_HEADER_VALUE.toLocaleString('en-US')} ASCII characters, without line breaks or surrounding spaces.`
  }
  return undefined
}

/** The request's `headers` object: trimmed names, values exactly as typed. */
export const credentialHeaderMap = (headers: readonly CredentialHeaderDraft[]): Record<string, string> =>
  Object.fromEntries(headers.map(header => [header.name.trim(), header.value]))
