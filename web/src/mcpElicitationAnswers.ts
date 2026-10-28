import { isOneOf } from './jsonValues.ts'
import {
  badRequestField, fail, mcpBrowserUrl, mcpElicitationStatuses, record,
  type McpElicitationAction, type McpElicitationField, type McpElicitationStatus, type McpStringFormat,
} from './mcp.ts'

// Answering an MCP elicitation (M2 wire contract §4): the card's form values, their validation and the
// answer's decoding. Loaded with the first elicitation card; the request decoders are mcp.ts's.

/** The server's storage bound on any text answer (McpElicitationForm.MaxStringValueLength), in UTF-16 code units. */
const MAX_TEXT_ANSWER = 10_000

const answerStatus: Record<McpElicitationAction, McpElicitationStatus> = { accept: 'accepted', decline: 'declined', cancel: 'cancelled' }

/** `200 { id, status }` of an answer: the request it answered, settled as asked. */
export function readMcpElicitationAnswer(value: unknown, elicitationId: string, action: McpElicitationAction): { id: string; status: McpElicitationStatus } {
  const body = record(value, 'body')
  if (body.id !== elicitationId) fail('id')
  const settled = isOneOf(mcpElicitationStatuses, body.status) ? body.status : fail('status')
  return settled === answerStatus[action] ? { id: elicitationId, status: settled } : fail('status')
}

/** Display name of a field: its title, else its name. */
export const mcpFieldLabel = (field: McpElicitationField) => field.title && field.title.length > 0 ? field.title : field.name

/** A field whose name or title asks for something secret-like; servers must not ask for these (MCP elicitation). */
export const mcpFieldLooksSecret = (field: McpElicitationField) =>
  /pass(?:word|wd|phrase)|secret|token|api[\s_-]?key/i.test(`${field.name} ${field.title ?? ''}`)

/** The editable value of one field: text for string, number, integer and enum; a flag; or the checked options. */
export type McpElicitationValue = string | boolean | string[]
export type McpElicitationDraft = Readonly<Record<string, McpElicitationValue>>
export type McpElicitationContent = Record<string, string | number | boolean | string[]>

/** The form's starting values: each field's default when it fits the field, else empty. */
export function mcpElicitationDraft(fields: readonly McpElicitationField[]): McpElicitationDraft {
  return Object.fromEntries(fields.map((field): [string, McpElicitationValue] => {
    const value = field.default
    const values = new Set(field.options?.map(option => option.value) ?? [])
    switch (field.type) {
      case 'boolean': return [field.name, value === true]
      case 'multi_enum': return [field.name, Array.isArray(value) ? value.filter(item => values.has(item)) : []]
      case 'enum': return [field.name, typeof value === 'string' && values.has(value) ? value : '']
      // A whole default beyond 2^53 is shown in its exact digits, which the field takes back exactly.
      case 'number': case 'integer': return [field.name, typeof value !== 'number' ? ''
        : field.type === 'integer' && !Number.isSafeInteger(value) ? BigInt(value).toString() : String(value)]
      default: return [field.name, typeof value === 'string' ? value : '']
    }
  }))
}

// The answer rules mirror the server's McpElicitationForm.Validate and Check exactly (one contract, two
// implementations): whatever this accepts the server accepts, and the reverse.
const numberInput = /^-?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$/
// The format grammars are the server's, character for character: one explicit whitespace set, ASCII digits.
const space = '\\t\\n\\v\\f\\r \\u0085\\u00A0\\u1680\\u2000-\\u200A\\u2028\\u2029\\u202F\\u205F\\u3000\\uFEFF'
const emailInput = new RegExp(`^[^@${space}]+@[^@${space}]+\\.[^@${space}]+$`)
// RFC 3986 URI at the character level (scheme ":" ...; at most one "#"); relative references and IRIs are refused.
const uriInput = /^[A-Za-z][A-Za-z0-9+.\-]*:(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?[\]]|%[0-9A-Fa-f]{2})*(?:#(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?]|%[0-9A-Fa-f]{2})*)?$/
const dateInput = /^([0-9]{4})-([0-9]{2})-([0-9]{2})$/
// RFC 3339 with upper-case T and Z, seconds and an offset.
const dateTimeInput = /^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2}):([0-9]{2})(?:\.[0-9]+)?(?:Z|[+-]([0-9]{2}):([0-9]{2}))$/

/** A calendar date of years 0001–9999 (proleptic Gregorian, as the server's DateTime.DaysInMonth). */
function validCalendarDate(year: number, month: number, day: number) {
  const leap = year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0)
  const days = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][month - 1]
  return year >= 1 && days !== undefined && day >= 1 && day <= days
}

function formatProblem(format: McpStringFormat, value: string): string | null {
  if (format === 'email') return emailInput.test(value) ? null : 'Enter an email address.'
  if (format === 'uri') return uriInput.test(value) ? null : 'Enter an absolute address, such as https://example.com.'
  const match = (format === 'date' ? dateInput : dateTimeInput).exec(value)
  const part = (index: number) => Number(match![index])
  const valid = match !== null && validCalendarDate(part(1), part(2), part(3))
    && (format === 'date' || part(4) < 24 && part(5) < 60 && part(6) < 60 && (match[7] === undefined || part(7) < 24 && part(8) < 60))
  return valid ? null : format === 'date' ? 'Enter a date as YYYY-MM-DD.' : 'Enter a date and time such as 2026-10-27T14:30:00Z.'
}

/** The server's TextBounds.IsPersistable: no NUL and no unpaired surrogate. */
function persistable(value: string) {
  return !/\0|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/.test(value)
}

/** The integer a decimal numeral denotes exactly, or null when it is not whole. */
function exactInteger(typed: string): bigint | null {
  const match = /^(-?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/.exec(typed)
  if (match === null) return null
  const [, sign, whole = '', fraction = '', exponent = '0'] = match
  const digits = BigInt(whole + fraction || '0')
  const scale = Number(exponent) - fraction.length
  if (!Number.isSafeInteger(scale)) return null
  const factor = 10n ** BigInt(Math.abs(scale))
  if (scale < 0 && digits % factor !== 0n) return null
  const value = scale < 0 ? digits / factor : digits * factor
  return sign === '-' ? -value : value
}

/**
 * A number as typed, or null. The server takes any finite JSON number, and for an integer field a whole one;
 * the value is sent as a JSON number. A whole number beyond 2^53 is taken only when it is exactly that number,
 * so typed digits are never rounded silently (every whole number the server accepts can be typed exactly).
 */
function parsedNumber(field: McpElicitationField, entered: string): number | null {
  const typed = entered.trim()
  const parsed = Number(typed)
  if (!numberInput.test(typed) || !Number.isFinite(parsed)) return null
  if (field.type !== 'integer') return parsed
  if (!Number.isInteger(parsed)) return null
  return Number.isSafeInteger(parsed) || exactInteger(typed) === BigInt(parsed) ? parsed : null
}

/** Whether the field's value is sent: a flag always; a required text and a required list always (an empty one
 * satisfies `required`, which means present); otherwise a value that was entered. */
function answered(field: McpElicitationField, value: McpElicitationValue | undefined): boolean {
  if (field.type === 'boolean') return true
  if (field.type === 'multi_enum') return field.required || (Array.isArray(value) && value.length > 0)
  if (field.type === 'string' && field.required) return true
  return typeof value === 'string' && value.length > 0
}

function fieldProblem(field: McpElicitationField, value: McpElicitationValue | undefined): string | null {
  if (!answered(field, value)) return field.required ? field.type === 'enum' ? 'Choose an option.' : 'This answer is required.' : null
  if (field.type === 'boolean') return null
  if (field.type === 'multi_enum') {
    const chosen = Array.isArray(value) ? value : []
    if (chosen.some(item => !field.options!.some(option => option.value === item))) return 'Choose only the listed options.'
    if (new Set(chosen).size !== chosen.length) return 'Choose each option once.'
    if (field.minItems !== null && chosen.length < field.minItems)
      return field.minItems === 1 ? 'Choose at least one option.' : `Choose at least ${field.minItems} options.`
    if (field.maxItems !== null && chosen.length > field.maxItems) return `Choose at most ${field.maxItems} option${field.maxItems === 1 ? '' : 's'}.`
    return null
  }
  const entered = typeof value === 'string' ? value : ''
  if (field.type === 'enum') return field.options!.some(option => option.value === entered) ? null : 'Choose one of the options.'
  if (field.type === 'integer' || field.type === 'number') {
    const parsed = parsedNumber(field, entered)
    if (parsed === null) {
      if (field.type !== 'integer') return 'Enter a number.'
      // A whole number that has no exact JSON (double) value would be sent rounded.
      const typed = Number(entered.trim())
      return numberInput.test(entered.trim()) && Number.isInteger(typed) && !Number.isSafeInteger(typed)
        ? 'This whole number is too large to send exactly; enter a smaller one.' : 'Enter a whole number.'
    }
    if (field.minimum !== null && parsed < field.minimum) return `Enter ${field.minimum} or more.`
    if (field.maximum !== null && parsed > field.maximum) return `Enter ${field.maximum} or less.`
    return null
  }
  if (entered.length > MAX_TEXT_ANSWER || !persistable(entered))
    return `Enter at most ${MAX_TEXT_ANSWER.toLocaleString()} UTF-16 code units of valid text (most emoji count as two).`
  // JSON Schema lengths count code points: an emoji is one character.
  const length = [...entered].length
  if (field.minLength !== null && length < field.minLength) return `Enter at least ${field.minLength} character${field.minLength === 1 ? '' : 's'}.`
  if (field.maxLength !== null && length > field.maxLength) return `Enter at most ${field.maxLength} character${field.maxLength === 1 ? '' : 's'}.`
  return field.format === null ? null : formatProblem(field.format, entered)
}

/** field name → the problem with its value, mirroring the server's validation of `content`. Empty when valid. */
export function validateMcpElicitation(fields: readonly McpElicitationField[], draft: McpElicitationDraft): Record<string, string> {
  const problems: Record<string, string> = {}
  for (const field of fields) {
    const problem = fieldProblem(field, draft[field.name])
    if (problem !== null) problems[field.name] = problem
  }
  return problems
}

/** The `content` of an accept for a valid draft, typed per field (integer and number as JSON numbers). */
export function mcpElicitationContent(fields: readonly McpElicitationField[], draft: McpElicitationDraft): McpElicitationContent {
  const content: McpElicitationContent = {}
  for (const field of fields) {
    const value = draft[field.name]
    if (!answered(field, value)) continue
    if (field.type === 'boolean') content[field.name] = value === true
    else if (field.type === 'multi_enum') {
      // Sent in the server's option order, whatever order they were checked in.
      const chosen = new Set(Array.isArray(value) ? value : [])
      content[field.name] = field.options!.map(option => option.value).filter(item => chosen.has(item))
    } else if (field.type === 'integer' || field.type === 'number') content[field.name] = Number((value as string).trim())
    else content[field.name] = typeof value === 'string' ? value : ''
  }
  return content
}

/** How the review step shows one field's answer. */
export function mcpElicitationAnswerText(field: McpElicitationField, draft: McpElicitationDraft): string {
  const value = draft[field.name]
  if (!answered(field, value)) return 'Not answered'
  const title = (item: string) => field.options?.find(option => option.value === item)?.title || item
  if (field.type === 'boolean') return value === true ? 'Yes' : 'No'
  if (field.type === 'multi_enum') return Array.isArray(value) && value.length > 0
    ? field.options!.filter(option => value.includes(option.value)).map(option => title(option.value)).join(', ') : 'None'
  if (field.type === 'enum') return title(value as string)
  if (field.type === 'integer' || field.type === 'number') return String(Number((value as string).trim()))
  return typeof value === 'string' && value.length > 0 ? value : 'Empty answer'
}

/** The field a `400 { error, field: "content.<name>" }` names, or null for a request-level refusal. */
export function mcpElicitationErrorField(failure: unknown, fields: readonly McpElicitationField[] | null): string | null {
  const field = badRequestField(failure)
  const name = field?.startsWith('content.') ? field.slice('content.'.length) : null
  return name !== null && fields?.some(item => item.name === name) ? name : null
}

/** A URL split for display: the host emphasized, with what makes it risky to open. */
export type McpUrlPresentation = {
  /** The normalized address that opens (hosts in punycode, as the browser shows them). */
  href: string
  before: string
  host: string
  after: string
  /** A host label is an internationalized (punycode) name, which can imitate another site's name. */
  punycode: boolean
  /** Plain http: the page and what you enter are not encrypted. */
  insecure: boolean
  /** A user name before the host (https://bank.example@other.example) disguises the real host. */
  userInfo: boolean
}

export function mcpUrlPresentation(value: string): McpUrlPresentation | null {
  const url = mcpBrowserUrl(value)
  if (url === null) return null
  const credentials = url.username || url.password ? `${url.username}${url.password ? `:${url.password}` : ''}@` : ''
  const before = `${url.protocol}//${credentials}`
  // `host` keeps a non-default port; the highlighted part is the name the page is served from.
  const host = url.host
  if (!url.href.startsWith(before + host)) return null
  return {
    href: url.href, before, host, after: url.href.slice(before.length + host.length),
    punycode: url.hostname.split('.').some(label => label.toLowerCase().startsWith('xn--')),
    insecure: url.protocol === 'http:',
    userInfo: credentials.length > 0,
  }
}

/** "4 min 05 s left", "35 s left" or "Expired", from the request's server-side expiry. */
export function mcpRemainingText(expiresAt: string, now: number): string {
  const seconds = Math.floor((Date.parse(expiresAt) - now) / 1_000)
  if (!(seconds > 0)) return 'Expired'
  if (seconds < 60) return `${seconds} s left`
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min ${String(seconds % 60).padStart(2, '0')} s left`
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min left`
}
