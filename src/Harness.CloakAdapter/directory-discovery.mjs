import { ChannelType, channelTypeName } from '@cloak-software/bot-sdk'

export const MAX_DIRECTORY_CHANNELS = 10_000
const text = (value, maximum, empty = false) => typeof value === 'string' && value.length <= maximum
  && (empty || value.trim().length > 0) && value.isWellFormed() && !value.includes('\0')
const sameId = value => value.replaceAll('-', '').toLowerCase()
const identifier = value => text(value, 500) && value === value.trim()
const failure = (message, retryable = true) => Object.assign(new Error(message), { retryable })

export function validateDirectoryCommand(command) {
  if (!command || !['directory_channels', 'directory_users'].includes(command.type)
      || !text(command.operationId, 100) || !text(command.scopeId, 500)
      || command.scopeId !== command.scopeId.trim()) throw failure('Invalid Cloak directory command.', false)
  if (command.type === 'directory_users' && (!text(command.query, 256) || command.query !== command.query.trim()
      || command.channelId != null && (!text(command.channelId, 500) || command.channelId !== command.channelId.trim())))
    throw failure('Invalid Cloak member name prefix or channel.', false)
  return command
}

function access(client, scopeId) {
  const permissions = client.permissions(scopeId)
  if (permissions == null) return null
  const visible = client.visibleChannelIds(scopeId)
  if (!Array.isArray(visible) || visible.length > MAX_DIRECTORY_CHANNELS || visible.some(id => !text(id, 500)))
    throw failure('Cloak returned invalid directory visibility.')
  const canView = client.can('view_text', scopeId) === true
  const ids = [...new Set(visible.map(sameId))].sort()
  return { canView, ids: new Set(ids), signature: JSON.stringify([canView, ids]) }
}

function check(client, scopeId, before, isCurrent, signal) {
  signal?.throwIfAborted()
  if (!isCurrent() || !client.user) throw failure('Cloak connection changed during directory discovery.')
  const current = access(client, scopeId)
  if (!current || !current.canView && current.ids.size === 0)
    throw failure('Cloak has not granted directory visibility in this server.', false)
  if (before !== null && before.signature !== current.signature)
    throw failure('Cloak server visibility changed during discovery. Retry the request.')
  return current
}

function projectChannels(channels) {
  if (!Array.isArray(channels) || channels.length > MAX_DIRECTORY_CHANNELS)
    throw failure('Cloak channel directory exceeds its metadata limit.', false)
  const ids = new Set()
  return channels.map(channel => {
    if (!identifier(channel?.id) || !text(channel.name, 500, true)
        || channel.groupId !== '' && !identifier(channel.groupId)
        || !Number.isInteger(channel.type) || channel.type < -2_147_483_648 || channel.type > 2_147_483_647
        || ids.has(sameId(channel.id))) throw failure('Cloak returned invalid or duplicate channel metadata.')
    ids.add(sameId(channel.id))
    const parentId = channel.groupId || null
    const addressable = parentId !== null && sameId(parentId) !== sameId(channel.id)
    const kind = !addressable ? 'unsupported' : channel.type === ChannelType.TEXT ? 'text'
      : channel.type === ChannelType.VOICE ? 'voice' : channel.type === ChannelType.FORUM ? 'forum' : 'unsupported'
    const canBind = kind !== 'unsupported'
    return { nativeConversationId: channel.id, name: channel.name, kind, nativeType: channel.type, parentId, canBind,
      availabilityNote: canBind ? null : !addressable ? 'This entry is not an addressable server channel.'
        : `Harness does not support Cloak ${channelTypeName(channel.type) ?? `type ${channel.type}`} bindings.` }
  })
}

export async function discoverDirectory(client, command, { isCurrent, signal, now = () => new Date() }) {
  validateDirectoryCommand(command)
  signal?.throwIfAborted()
  if (!client?.user || !isCurrent()) throw failure('Cloak directory discovery requires a connected account.')
  const botId = client.user.id
  const current = () => isCurrent() && client.user?.id === botId
  const before = access(client, command.scopeId)
  // This mapped SDK call owns serialized server selection and returns only
  // server-filtered visible channels. It never joins or moves voice membership.
  const channels = projectChannels(await client.fetchChannels(command.scopeId))
  const authority = check(client, command.scopeId, before, current, signal)
  const visibleChannels = authority.canView ? channels : channels.filter(channel => authority.ids.has(sameId(channel.nativeConversationId)))
  // Keep publication authority separate from the wire DTO. The owner must
  // revalidate it after this async function's fulfillment handoff.
  if (command.type === 'directory_channels') return { botId, authority,
    data: { scopeId: command.scopeId, observedAt: now().toISOString(), channels: visibleChannels } }
  if (command.channelId != null && !visibleChannels.some(channel => sameId(channel.nativeConversationId) === sameId(command.channelId)))
    throw failure('The selected channel is not visible in this server.', false)
  const found = await client.searchMembers(command.scopeId, command.query,
    { channelId: command.channelId ?? undefined, limit: 25, signal })
  check(client, command.scopeId, authority, current, signal)
  if (!Array.isArray(found) || found.length > 25) throw failure('Cloak member search exceeded its result limit.')
  const ids = new Set()
  const users = found.map(user => {
    if (!identifier(user?.userId) || ids.has(sameId(user.userId)) || typeof user.isBot !== 'boolean'
        || ['username', 'displayName', 'nickname'].some(field => !text(user[field], 500, true)))
      throw failure('Cloak returned invalid member search metadata.')
    ids.add(sameId(user.userId))
    let avatarUrl = null
    if (text(user.icon, 2048)) {
      try { const icon = new URL(user.icon); if (['http:', 'https:'].includes(icon.protocol) && !icon.username && !icon.password) avatarUrl = user.icon }
      catch { /* Icons need not be URLs; expose only usable optional URL metadata. */ }
    }
    return { nativeUserId: user.userId, username: user.username, displayName: user.displayName,
      nickname: user.nickname, isBot: user.isBot, avatarUrl }
  })
  return { botId, authority,
    data: { scopeId: command.scopeId, query: command.query, observedAt: now().toISOString(), matchPolicy: 'prefix', users } }
}

export function createDirectoryCommandRuntime(client, { enqueue, getEpoch, isCurrent, emitResult, serialize, errorText }) {
  const operations = new Map()
  let closed = false
  return {
    handle(command) {
      const operationId = text(command?.operationId, 100) ? command.operationId : null
      if (closed || operations.size >= 4 || operations.has(operationId)) {
        emitResult({ type: 'directory_result', operationId, succeeded: false, retryable: true,
          error: 'Cloak directory admission is closed or full.' })
        return Promise.resolve()
      }
      const controller = new AbortController(), epoch = getEpoch()
      const entry = { controller, task: null }
      operations.set(operationId, entry)
      entry.task = Promise.resolve().then(() => enqueue(async () => {
        const current = () => !closed && epoch.ready && getEpoch() === epoch && isCurrent()
        const { data, authority, botId } = await discoverDirectory(client, command,
          { signal: controller.signal, isCurrent: current })
        // Bound before final emission so a large directory is a normal failed
        // operation, not a fatal shared line-protocol overflow.
        serialize({ type: 'directory_result', operationId: '\0'.repeat(100), succeeded: true, retryable: false, data })
        // Fulfillment is another handoff: scope authority, bot identity or the
        // transport may change before this continuation. No suspension follows
        // this final authority check before publication.
        check(client, command.scopeId, authority, () => current() && client.user?.id === botId, controller.signal)
        emitResult({ type: 'directory_result', operationId, succeeded: true, retryable: false, data })
      })).catch(reason => emitResult({ type: 'directory_result', operationId, succeeded: false,
        retryable: reason?.retryable !== false, error: errorText(reason) }))
        .finally(() => operations.delete(operationId))
      return entry.task
    },
    close() {
      closed = true
      for (const entry of operations.values()) entry.controller.abort(new Error('Cloak directory discovery is shutting down.'))
    },
    async settled() { await Promise.allSettled([...operations.values()].map(entry => entry.task)) },
  }
}
