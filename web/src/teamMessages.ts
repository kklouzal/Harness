// A team's board and messages (GET /api/conversations/{id}/team/messages; docs/api.md#team-messages), read-only for the
// user: the main agent talks with its team and relays. Pages of the newest messages before a (createdAt, id) cursor, oldest
// first; the Chat page's Team messages view (TeamMessages.tsx) keeps the newest page current and loads older ones on request.
import { isOneOf, isRecord, isUuid } from './jsonValues.ts'

const teamMessageKinds = ['task', 'message', 'post'] as const
export type TeamMessageKind = typeof teamMessageKinds[number]

export type TeamMessage = {
  id: string
  /** task: the prompt a member was created with; message: a direct team send; post: a board post. */
  kind: TeamMessageKind
  /** A post's number on the board; null for the other kinds. */
  number: number | null
  /** A member handle, or "main" for the team's root agent. */
  sender: string
  senderRetired: boolean
  /** task: the created member; message: one or more; post: none, or the replied post's author when the reply was pushed to it. */
  recipients: string[]
  /** For a post replying to another: that post's number. */
  replyTo: number | null
  body: string
  createdAt: string
}

export type TeamMessagePage = { items: TeamMessage[]; hasMore: boolean }

/** The server's bounds: a page's items and a body's characters. */
const TEAM_MESSAGE_PAGE_SIZE = 100
const MAX_TEAM_MESSAGE_CHARACTERS = 16_000
/** The most messages the view keeps after loading older pages (ten pages). */
export const MAX_KEPT_TEAM_MESSAGES = 1_000
export const MAIN_SENDER = 'main'

const HANDLE = /^[a-z][a-z0-9-]{0,22}[0-9]$/
const isParticipant = (value: unknown): value is string => value === MAIN_SENDER || (typeof value === 'string' && HANDLE.test(value))
const isPositive = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value > 0
const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.length <= 40 && Number.isFinite(Date.parse(value))

function isTeamMessage(value: unknown): value is TeamMessage {
  if (!isRecord(value) || !isUuid(value.id) || !isOneOf(teamMessageKinds, value.kind)
    || !isParticipant(value.sender) || typeof value.senderRetired !== 'boolean' || (value.sender === MAIN_SENDER && value.senderRetired)
    || !Array.isArray(value.recipients) || !value.recipients.every(isParticipant)
    || new Set(value.recipients).size !== value.recipients.length
    // The bound is in characters (code points), which never exceed the UTF-16 units of the same text.
    || typeof value.body !== 'string' || value.body.length === 0 || [...value.body].length > MAX_TEAM_MESSAGE_CHARACTERS
    || !isTimestamp(value.createdAt)) return false
  const recipients = value.recipients as string[]
  switch (value.kind) {
    case 'task': return value.number === null && value.replyTo === null && recipients.length === 1 && recipients[0] !== MAIN_SENDER
      && recipients[0] !== value.sender
    case 'message': return value.number === null && value.replyTo === null && recipients.length >= 1
    case 'post':
      // A reply refers to an earlier post; only a reply is pushed, to that post's author.
      return isPositive(value.number) && (value.replyTo === null ? recipients.length === 0
        : isPositive(value.replyTo) && value.replyTo < value.number && recipients.length <= 1)
  }
}

/** A page: at most the server's bound of valid messages, each once, oldest first, post numbers unique. */
export function decodeTeamMessagePage(value: unknown): TeamMessagePage {
  if (!isRecord(value) || typeof value.hasMore !== 'boolean' || !Array.isArray(value.items) || value.items.length > TEAM_MESSAGE_PAGE_SIZE
    || !value.items.every(isTeamMessage)) throw new Error('The team messages response is invalid.')
  const items = value.items
  const numbers = items.flatMap(item => item.number === null ? [] : [item.number])
  if (new Set(items.map(item => item.id)).size !== items.length || new Set(numbers).size !== numbers.length
    || !items.every((item, index) => index === 0 || Date.parse(items[index - 1]!.createdAt) <= Date.parse(item.createdAt)))
    throw new Error('The team messages response is invalid.')
  return { items, hasMore: value.hasMore }
}

/**
 * The newest page, or the page before a held message: the server orders by (createdAt, id), and the cursor names both, so
 * messages created at the same instant are neither skipped nor repeated across pages.
 */
export const teamMessagesPath = (conversationId: string, before: Pick<TeamMessage, 'createdAt' | 'id'> | null): string =>
  `/api/conversations/${encodeURIComponent(conversationId)}/team/messages${before === null ? ''
    : `?before=${encodeURIComponent(before.createdAt)}&beforeId=${encodeURIComponent(before.id)}`}`

/**
 * The held messages after a fresh newest page: the older ones loaded before are kept when the page still overlaps them;
 * a complete page, or one past a gap (more new messages than a page since the last read), replaces them.
 */
export function withNewestPage(current: TeamMessagePage | null, page: TeamMessagePage): TeamMessagePage {
  if (current === null || !page.hasMore || page.items.length === 0) return page
  const ids = new Set(page.items.map(item => item.id))
  if (!current.items.some(item => ids.has(item.id))) return page
  const first = Date.parse(page.items[0]!.createdAt)
  const older = current.items.filter(item => !ids.has(item.id) && Date.parse(item.createdAt) <= first)
  return older.length === 0 ? page : bounded({ items: [...older, ...page.items], hasMore: current.hasMore })
}

/** The held messages after an older page (read before the oldest held one). */
export function withOlderPage(current: TeamMessagePage, page: TeamMessagePage): TeamMessagePage {
  const ids = new Set(current.items.map(item => item.id))
  return bounded({ items: [...page.items.filter(item => !ids.has(item.id)), ...current.items], hasMore: page.hasMore })
}

/** At most MAX_KEPT_TEAM_MESSAGES, the newest; the view offers no older page once it holds that many. */
const bounded = (page: TeamMessagePage): TeamMessagePage => page.items.length <= MAX_KEPT_TEAM_MESSAGES ? page
  : { items: page.items.slice(page.items.length - MAX_KEPT_TEAM_MESSAGES), hasMore: true }

/** A message's time for the list: the time alone on the viewer's current day, with the date before it on any other
 * (a team can run past midnight, and its transcript is read on later days). */
export function teamMessageTime(value: string, now: Date, locale?: string | string[], timeZone?: string): string {
  const date = new Date(value)
  const zone = timeZone ? { timeZone } : {}
  const day = (item: Date) => item.toLocaleDateString('en-CA', zone)
  const time = date.toLocaleTimeString(locale ?? [], { hour: '2-digit', minute: '2-digit', ...zone })
  return day(date) === day(now) ? time : `${date.toLocaleDateString(locale ?? [], { month: 'short', day: 'numeric', ...zone })}, ${time}`
}
