import { useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDateTime } from './dateTime.ts'
import { channelDirectoryPath, decodeChannelDirectory, type ChannelDirectory,
  type ChannelDirectoryEntry, type ChannelDirectoryKind, type ChannelDiscoveryRequest } from './channelDiscovery.ts'

export type ChannelDirectoryPickerProps = {
  accountId: string
  accountRevision: number
  scopeId: string
  selectedChannelId: string
  disabled: boolean
  request: ChannelDiscoveryRequest
  onSelect: (channel: ChannelDirectoryEntry) => void
  active?: boolean
}

const groups: Array<{ kind: ChannelDirectoryKind; label: string }> = [
  { kind: 'text', label: 'Text channels' }, { kind: 'voice', label: 'Voice channels' },
  { kind: 'forum', label: 'Forums' },
  { kind: 'unsupported', label: 'Unsupported channels' },
]
const pageSize = 200

/** Native directory selection supplements the existing manual address fields. */
export function ChannelDirectoryPicker({ accountId, accountRevision, scopeId, selectedChannelId, disabled, request, onSelect,
  active = true }: ChannelDirectoryPickerProps) {
  const id = useId()
  // Disabled is admission state (a parent write in progress), not a new directory owner: a failed save
  // or a voice action must not discard the loaded channels and filters.
  const identity = JSON.stringify([accountId, accountRevision, scopeId, active])
  const current = useRef(identity)
  const generation = useRef(0)
  const pending = useRef<AbortController | null>(null)
  const [directory, setDirectory] = useState<{ identity: string; value: ChannelDirectory } | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [nameFilter, setNameFilter] = useState('')
  const [typeFilter, setTypeFilter] = useState<ChannelDirectoryKind | 'all'>('all')
  const [visibleCount, setVisibleCount] = useState(pageSize)
  useLayoutEffect(() => {
    current.current = identity
    generation.current++
    pending.current?.abort()
    pending.current = null
    setDirectory(null); setError(null); setLoading(false)
    setNameFilter(''); setTypeFilter('all'); setVisibleCount(pageSize)
    return () => { generation.current++; pending.current?.abort(); pending.current = null }
  }, [identity, request])

  async function load() {
    if (!active || disabled || pending.current) return
    let path: string
    try { path = channelDirectoryPath(accountId, scopeId) }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Enter a server ID before loading channels.'); return }
    const controller = new AbortController()
    pending.current = controller
    const started = ++generation.current
    setLoading(true); setError(null); setDirectory(null)
    setVisibleCount(pageSize)
    const isCurrent = () => !controller.signal.aborted && started === generation.current && current.current === identity
    try {
      const response = await request<unknown>(path, { signal: controller.signal })
      if (isCurrent()) setDirectory({ identity, value: decodeChannelDirectory(response, scopeId.trim()) })
    } catch (reason) {
      if (isCurrent()) setError(reason instanceof Error ? reason.message : 'Channels could not be loaded.')
    } finally {
      if (pending.current === controller) pending.current = null
      if (isCurrent()) setLoading(false)
    }
  }

  const visible = directory?.identity === identity ? directory.value : null
  const filtered = useMemo(() => {
    const query = nameFilter.trim().toLowerCase()
    return (visible?.channels ?? []).filter(channel => (typeFilter === 'all' || channel.kind === typeFilter)
      && (!query || channel.name.toLowerCase().includes(query) || channel.nativeConversationId.toLowerCase().includes(query)))
  }, [visible, nameFilter, typeFilter])
  const grouped = useMemo(() => {
    const result = new Map<ChannelDirectoryKind, ChannelDirectoryEntry[]>()
    for (const channel of filtered.slice(0, visibleCount)) {
      const entries = result.get(channel.kind)
      if (entries) entries.push(channel)
      else result.set(channel.kind, [channel])
    }
    return result
  }, [filtered, visibleCount])
  if (!active) return null
  return <section aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} channel-directory-picker`}>
    <WorkspaceSurfaceHeader title="Browse server channels" titleId={`${id}-title`} headingLevel="h4"
      description="Load the selected server's current channel directory, then choose an eligible channel. Manual address fields remain available."
      actions={<button type="button" disabled={disabled || loading || !scopeId.trim() || !accountId}
        onClick={() => { void load() }}>Load channels</button>} />
    {loading && <p role="status">Loading server channels…</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {visible && <>
      <p className="muted">Observed <time dateTime={visible.observedAt}>{formatDateTime(visible.observedAt)}</time></p>
      <div className={workspaceClasses.toolbar}>
        <label htmlFor={`${id}-filter`}>Filter channel names or IDs</label>
        <input id={`${id}-filter`} value={nameFilter} maxLength={500} disabled={disabled || loading}
          onChange={event => { setNameFilter(event.target.value); setVisibleCount(pageSize) }}
          onKeyDown={event => { if (event.key === 'Enter') event.preventDefault() }} />
        <label htmlFor={`${id}-type`}>Channel type</label>
        <select id={`${id}-type`} value={typeFilter} disabled={disabled || loading}
          onChange={event => { setTypeFilter(event.target.value as ChannelDirectoryKind | 'all'); setVisibleCount(pageSize) }}>
          <option value="all">All types</option>
          {groups.map(group => <option value={group.kind} key={group.kind}>{group.label}</option>)}
        </select>
      </div>
      <p role="status">Showing {Math.min(visibleCount, filtered.length)} of {filtered.length} matching channels · {visible.channels.length} total.</p>
      {visible.channels.length === 0 && <p role="status">No channels were returned for this server.</p>}
      {visible.channels.length > 0 && filtered.length === 0 && <p>No channels match these filters.</p>}
      <div id={`${id}-results`}>
      {groups.map(({ kind, label }) => {
        const entries = grouped.get(kind)
        if (!entries?.length) return null
        return <section aria-labelledby={`${id}-${kind}`} key={kind}>
          <h4 id={`${id}-${kind}`}>{label}</h4>
          <ul className={workspaceClasses.list}>{entries.map(channel => <li className={workspaceClasses.row} key={channel.nativeConversationId}>
            <div><strong>{channel.name || 'Channel name unavailable'}</strong> <code>{channel.nativeConversationId}</code>
              <small>{channel.kind}{channel.parentId ? ` · Parent: ${channel.parentId}` : ''}</small>
              {channel.availabilityNote && <p className="muted">{channel.availabilityNote}</p>}</div>
            <button type="button" aria-label={`Select channel ${channel.nativeConversationId}`}
              aria-pressed={selectedChannelId === channel.nativeConversationId}
              disabled={disabled || loading || !channel.canBind || kind === 'unsupported'}
              onClick={() => { if (current.current === identity) onSelect(channel) }}>Select</button>
          </li>)}</ul>
        </section>
      })}
      </div>
      {visibleCount < filtered.length && <button type="button" aria-controls={`${id}-results`} disabled={disabled || loading}
        onClick={() => setVisibleCount(count => Math.min(count + pageSize, filtered.length))}>Show more channels</button>}
    </>}
  </section>
}
