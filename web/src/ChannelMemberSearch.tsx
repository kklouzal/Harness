import { useId, useLayoutEffect, useRef, useState } from 'react'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDateTime } from './dateTime.ts'
import { keepFocusInSection } from './focusRestore.ts'
import { channelMembersPath, decodeChannelMembers, validChannelMemberQuery, channelMemberLabel, type ChannelDirectoryUser,
  type ChannelDiscoveryRequest, type ChannelMemberDirectory } from './channelDiscovery.ts'

export type ChannelMemberSearchProps = {
  accountId: string
  accountRevision: number
  scopeId: string
  channelId?: string | undefined
  disabled: boolean
  request: ChannelDiscoveryRequest
  onSelect: (user: ChannelDirectoryUser) => Promise<void> | void
  active?: boolean
  /** What choosing a member does here, when it is not adding them to a list: the button's word and the notice after it. */
  action?: { label: string; done: (name: string) => string; description: string }
}

/** Search actual profile names; identifiers remain the authority for selection. */
export function ChannelMemberSearch({ accountId, accountRevision, scopeId, channelId, disabled, request, onSelect,
  active = true, action }: ChannelMemberSearchProps) {
  const id = useId()
  // Busy/disabled is admission state, not a new search owner. Parent writes
  // toggle it while onSelect is pending; keep that operation's real receipt.
  const identity = JSON.stringify([accountId, accountRevision, scopeId, channelId ?? null, active])
  const current = useRef(identity)
  const mounted = useRef(true)
  const generation = useRef(0)
  const pending = useRef<AbortController | null>(null)
  const selection = useRef<object | null>(null)
  const [query, setQuery] = useState('')
  const [directory, setDirectory] = useState<{ identity: string; value: ChannelMemberDirectory } | null>(null)
  const [loading, setLoading] = useState(false)
  const [adding, setAdding] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  useLayoutEffect(() => {
    mounted.current = true
    current.current = identity
    generation.current++
    pending.current?.abort()
    pending.current = null
    setDirectory(null); setError(null); setNotice(null); setLoading(false); setQuery('')
    // An asynchronous selection belongs to its caller until actual settlement.
    // Hiding/changing the search never makes that already-started write retryable.
    return () => { mounted.current = false; generation.current++; pending.current?.abort(); pending.current = null }
  }, [identity, request])

  function changeQuery(value: string) {
    generation.current++
    pending.current?.abort()
    pending.current = null
    setQuery(value); setDirectory(null); setError(null); setNotice(null); setLoading(false)
  }

  async function search() {
    if (!active || disabled || pending.current) return
    const prefix = query.trim()
    let path: string
    try { path = channelMembersPath(accountId, scopeId, prefix, channelId) }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Enter a server ID and a name prefix before searching.'); return }
    const controller = new AbortController()
    pending.current = controller
    const started = ++generation.current
    setLoading(true); setError(null); setNotice(null); setDirectory(null)
    const isCurrent = () => !controller.signal.aborted && started === generation.current && current.current === identity
    try {
      const response = await request<unknown>(path, { signal: controller.signal })
      if (isCurrent()) setDirectory({ identity, value: decodeChannelMembers(response, scopeId.trim(), prefix) })
    } catch (reason) {
      if (isCurrent()) setError(reason instanceof Error ? reason.message : 'Members could not be searched.')
    } finally {
      if (pending.current === controller) pending.current = null
      if (isCurrent()) setLoading(false)
    }
  }

  async function add(user: ChannelDirectoryUser) {
    if (!active || disabled || selection.current || current.current !== identity) return
    const operation = {}
    selection.current = operation
    const started = generation.current
    setAdding(true); setError(null); setNotice(null)
    try {
      await onSelect(user)
      if (current.current === identity && started === generation.current)
        setNotice((action?.done ?? ((name: string) => `Added ${name}.`))(channelMemberLabel(user) || user.nativeUserId))
    } catch (reason) {
      if (current.current === identity && started === generation.current)
        setError(reason instanceof Error ? reason.message : 'The member could not be added.')
    } finally {
      if (selection.current === operation) { selection.current = null; if (mounted.current) setAdding(false) }
    }
  }

  const visible = directory?.identity === identity ? directory.value : null
  if (!active) return null
  const canSearch = !disabled && !loading && Boolean(accountId && scopeId.trim()) && validChannelMemberQuery(query)
  return <section aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} channel-member-search`}>
    <WorkspaceSurfaceHeader title="Find server members" titleId={`${id}-title`} headingLevel="h4"
      description={action?.description ?? 'Search by the start of a username, display name or nickname, then add the person. What is saved is their Cloak user ID.'} />
    <div className={workspaceClasses.toolbar}>
      <label htmlFor={`${id}-query`}>Member name prefix</label>
      <input id={`${id}-query`} type="search" enterKeyHint="search" placeholder="Start typing a name" value={query} maxLength={256} disabled={disabled}
        aria-describedby={`${id}-help`} onChange={event => changeQuery(event.target.value)}
        onKeyDown={event => { if (event.key === 'Enter' && !event.nativeEvent.isComposing) { event.preventDefault(); if (canSearch) void search() } }} />
      <button type="button" disabled={!canSearch}
        onClick={keepFocusInSection(search)}>Search members</button>
    </div>
    <small id={`${id}-help`}>{!scopeId.trim() ? 'Enter the server ID before searching.' : 'Press Enter or choose Search members to see up to 25 matches.'}</small>
    {loading && <p role="status">Searching members…</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
    {visible && <>
      <p className="muted">Observed <time dateTime={visible.observedAt}>{formatDateTime(visible.observedAt)}</time></p>
      {visible.users.length === 0 && <p role="status">No members matched this name prefix.</p>}
      <ul className={workspaceClasses.list}>{visible.users.map((user, index) => <li className={workspaceClasses.row} key={user.nativeUserId}>
        <div><strong id={`${id}-member-${index}`}>{channelMemberLabel(user) || 'Profile name unavailable'}</strong> <code>{user.nativeUserId}</code>
          {user.username && <small>Username: {user.username}</small>}
          {user.nickname && <small>Nickname: {user.nickname}</small>}
          {user.isBot && <small>Bot account</small>}</div>
        <button type="button" aria-describedby={`${id}-member-${index}`} aria-label={`${action?.label ?? 'Add'} member ${user.nativeUserId}`} disabled={disabled || adding || loading}
          onClick={keepFocusInSection(() => add(user))}>{action?.label ?? 'Add'}</button>
      </li>)}</ul>
    </>}
  </section>
}
