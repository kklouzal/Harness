import { hasServerText, isRecord } from './jsonValues.ts'

export type ChannelDiscoveryRequest = <T>(path: string, init?: RequestInit) => Promise<T>
export type ChannelDirectoryKind = 'text' | 'voice' | 'forum' | 'unsupported'
export type ChannelDirectoryEntry = {
  nativeConversationId: string
  name: string
  kind: ChannelDirectoryKind
  nativeType: number
  parentId: string | null
  canBind: boolean
  availabilityNote: string | null
}
export type ChannelDirectory = { scopeId: string; observedAt: string; channels: ChannelDirectoryEntry[] }
export type ChannelDirectoryUser = {
  nativeUserId: string
  username?: string | null
  displayName?: string | null
  nickname?: string | null
  isBot: boolean
  avatarUrl?: string | null
}
export type ChannelMemberDirectory = {
  scopeId: string
  query: string
  observedAt: string
  matchPolicy: 'prefix'
  users: ChannelDirectoryUser[]
}

export const channelDirectoryLimit = 10_000
export const channelMemberResultLimit = 25

const text = (value: unknown, maximum: number, empty = false): value is string => {
  if (typeof value !== 'string' || value.length > maximum || (!empty && !hasServerText(value)) || value.includes('\0')) return false
  for (let index = 0; index < value.length; index++) {
    const unit = value.charCodeAt(index)
    if (unit >= 0xd800 && unit <= 0xdbff) {
      const next = value.charCodeAt(++index)
      if (!(next >= 0xdc00 && next <= 0xdfff)) return false
    } else if (unit >= 0xdc00 && unit <= 0xdfff) return false
  }
  return true
}
const identifier = (value: unknown): value is string => text(value, 500) && value === value.trim()
const observed = (value: unknown): value is string => text(value, 100)
  && /T.*(?:Z|[+-]\d{2}:\d{2})$/i.test(value) && Number.isFinite(Date.parse(value))
const nullableText = (value: unknown, maximum: number): value is string | null => value === null || text(value, maximum, true)

export const validChannelMemberQuery = (value: string): boolean => text(value.trim(), 256)

export function channelDirectoryPath(accountId: string, scopeId: string): string {
  scopeId = scopeId.trim()
  if (!identifier(accountId) || !identifier(scopeId)) throw new Error('Select an account and enter a server ID before loading channels.')
  return `/api/channel-accounts/${encodeURIComponent(accountId)}/directory?${new URLSearchParams({ scopeId })}`
}

export function channelMembersPath(accountId: string, scopeId: string, query: string, channelId?: string): string {
  scopeId = scopeId.trim()
  query = query.trim()
  if (!identifier(accountId) || !identifier(scopeId) || !validChannelMemberQuery(query)
      || channelId !== undefined && !identifier(channelId))
    throw new Error('Member search requires an account, a server ID, and a name prefix of 1–256 characters.')
  const parameters = new URLSearchParams({ scopeId, query })
  if (channelId !== undefined) parameters.set('channelId', channelId)
  return `/api/channel-accounts/${encodeURIComponent(accountId)}/directory/users?${parameters}`
}

export function decodeChannelDirectory(value: unknown, expectedScopeId: string): ChannelDirectory {
  const invalid = () => new Error('Channel directory response is invalid or belongs to a different server.')
  if (!isRecord(value) || value.scopeId !== expectedScopeId || !identifier(value.scopeId)
      || !observed(value.observedAt) || !Array.isArray(value.channels) || value.channels.length > channelDirectoryLimit)
    throw invalid()
  const ids = new Set<string>()
  const channels = value.channels.map((item: unknown): ChannelDirectoryEntry => {
    if (!isRecord(item) || !identifier(item.nativeConversationId) || ids.has(item.nativeConversationId)
        || !text(item.name, 500, true) || typeof item.kind !== 'string' || !['text', 'voice', 'forum', 'unsupported'].includes(item.kind)
        || typeof item.nativeType !== 'number' || !Number.isInteger(item.nativeType) || item.nativeType < -2_147_483_648 || item.nativeType > 2_147_483_647
        || !(item.parentId === null || identifier(item.parentId)) || typeof item.canBind !== 'boolean'
        || !nullableText(item.availabilityNote, 500)) throw invalid()
    ids.add(item.nativeConversationId)
    return { nativeConversationId: item.nativeConversationId, name: item.name, kind: item.kind as ChannelDirectoryKind,
      nativeType: item.nativeType, parentId: item.parentId, canBind: item.canBind, availabilityNote: item.availabilityNote }
  })
  return { scopeId: value.scopeId, observedAt: value.observedAt, channels }
}

export function decodeChannelMembers(value: unknown, expectedScopeId: string, expectedQuery: string): ChannelMemberDirectory {
  const invalid = () => new Error('Member search response is invalid or belongs to a different server or query.')
  if (!isRecord(value) || value.scopeId !== expectedScopeId || !identifier(value.scopeId)
      || value.query !== expectedQuery || typeof value.query !== 'string' || !validChannelMemberQuery(value.query) || value.query !== value.query.trim()
      || value.matchPolicy !== 'prefix' || !observed(value.observedAt) || !Array.isArray(value.users)
      || value.users.length > channelMemberResultLimit) throw invalid()
  const ids = new Set<string>()
  const users = value.users.map((item: unknown): ChannelDirectoryUser => {
    if (!isRecord(item) || !identifier(item.nativeUserId) || ids.has(item.nativeUserId) || typeof item.isBot !== 'boolean'
        || ['username', 'displayName', 'nickname'].some(key => Object.hasOwn(item, key) && !nullableText(item[key], 500))
        || Object.hasOwn(item, 'avatarUrl') && !nullableText(item.avatarUrl, 2_048)) throw invalid()
    ids.add(item.nativeUserId)
    return { nativeUserId: item.nativeUserId, isBot: item.isBot,
      ...(Object.hasOwn(item, 'username') ? { username: item.username as string | null } : {}),
      ...(Object.hasOwn(item, 'displayName') ? { displayName: item.displayName as string | null } : {}),
      ...(Object.hasOwn(item, 'nickname') ? { nickname: item.nickname as string | null } : {}),
      ...(Object.hasOwn(item, 'avatarUrl') ? { avatarUrl: item.avatarUrl as string | null } : {}) }
  })
  return { scopeId: value.scopeId, query: value.query, observedAt: value.observedAt, matchPolicy: 'prefix', users }
}

/** Readable optional profile labels; native identities and query echoes stay untouched. */
export function normalizeProfileLabel(value: string | null | undefined): string | null {
  // .NET optional text trims Unicode White_Space (including0085); JS also trims
  // FEFF. Empty metadata is unknown, never a present blank ACL label.
  return value?.replace(/^[\p{White_Space}\uFEFF]+|[\p{White_Space}\uFEFF]+$/gu, '') || null
}

export function channelMemberLabel(user: Pick<ChannelDirectoryUser, 'nickname' | 'displayName' | 'username'>): string | null {
  for (const value of [user.nickname, user.displayName, user.username]) {
    const label = normalizeProfileLabel(value)
    if (label !== null) return label
  }
  return null
}
