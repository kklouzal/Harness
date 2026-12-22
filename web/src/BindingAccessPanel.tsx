import { useEffect, useState } from 'react'
import type { ChannelAccount, ChannelBinding, ChannelVoiceSession } from './channelManagement.ts'
import { accountAuthenticationReady, bindingVoiceJoined } from './channelManagement.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatDateTime } from './dateTime.ts'
import { ChannelMemberSearch } from './ChannelMemberSearch.tsx'
import { decodeBindingVoiceParticipants, setBindingUserAccess, type BindingAllowedUser, type BindingVoiceParticipants } from './channelBindingAccess.ts'
import { channelMemberLabel, type ChannelDiscoveryRequest, type ChannelDirectoryUser } from './channelDiscovery.ts'

type Props = {
  binding: ChannelBinding
  account: ChannelAccount
  active: boolean
  editing: boolean
  mutation: boolean
  pollMilliseconds: number
  voiceSession: ChannelVoiceSession | null
  request: ChannelDiscoveryRequest
  onSave: (users: BindingAllowedUser[]) => Promise<void>
}

/** Selected-binding access controls use ACL-only revisioned writes, never full configuration replay. */
export function BindingAccessPanel({ binding, account, active, editing, mutation, pollMilliseconds, voiceSession, request, onSave }: Props) {
  const [roster, setRoster] = useState<{ key: string; value: BindingVoiceParticipants | null } | null>(null)
  const [rosterError, setRosterError] = useState<string | null>(null)
  const [accessError, setAccessError] = useState<string | null>(null)
  const [refresh, setRefresh] = useState(0)
  const key = `${binding.id}\n${binding.accountId}\n${account.revision}\n${binding.nativeScopeId}\n${binding.nativeConversationId}`
  const enabled = active && binding.channelMode === 'voice' && account.type === 'cloak'
    && account.enabled && accountAuthenticationReady(account) && binding.enabled && binding.nativeAvailable
  const joined = bindingVoiceJoined(voiceSession, binding)
  useEffect(() => {
    setRosterError(null)
    setRoster(null)
    if (!enabled) { setRoster(null); return }
    const controller = new AbortController()
    const read = async () => {
      try {
        const value = decodeBindingVoiceParticipants(await request<unknown>(
          `/api/channel-bindings/${encodeURIComponent(binding.id)}/voice/participants`,
          { signal: controller.signal }), binding)
        if (controller.signal.aborted) return
        setRoster({ key, value }); setRosterError(null)
      } catch (reason) {
        if (!controller.signal.aborted) {
          setRoster(null)
          setRosterError(reason instanceof Error ? reason.message : 'Voice participants could not be loaded.')
        }
      }
    }
    pollWhileVisible(read, () => pollMilliseconds, controller.signal)
    return () => controller.abort()
    // joined: a join or leave reads the roster at once, so the names appear with it instead of at the next poll.
  }, [enabled, key, request, pollMilliseconds, refresh, joined])
  const exactVoiceSession = enabled && !rosterError && roster?.key === key && roster.value === null
    && bindingVoiceJoined(voiceSession, binding) ? voiceSession : null
  const current = enabled && roster?.key === key ? roster.value ?? (exactVoiceSession ? {
    observedAt: null, participants: exactVoiceSession.participants.map((user) => ({ ...user, displayName: null })),
  } : null) : null
  const accessDisabled = mutation || editing
  async function saveUserAccess(nativeUserId: string, displayName: string | null, allowed: boolean) {
    setAccessError(null)
    await onSave(setBindingUserAccess(binding.allowedUsers, nativeUserId, displayName, allowed))
  }
  async function changeAccess(nativeUserId: string, displayName: string | null, allowed: boolean) {
    try { await saveUserAccess(nativeUserId, displayName, allowed) }
    catch (reason) { setAccessError(reason instanceof Error ? reason.message : 'Access could not be updated.') }
  }
  async function removeEntry(nativeUserId: string) {
    try { setAccessError(null); await onSave(binding.allowedUsers.filter((user) => user.nativeUserId !== nativeUserId)
      .map(({ nativeUserId, displayName, enabled }) => ({ nativeUserId, displayName, enabled }))) }
    catch (reason) { setAccessError(reason instanceof Error ? reason.message : 'Access could not be updated.') }
  }
  const addMember = (user: ChannelDirectoryUser) => saveUserAccess(user.nativeUserId,
    channelMemberLabel(user), true)
  return <section className={`${workspaceClasses.surface} binding-access-panel`} aria-label="Binding access">
    <WorkspaceSurfaceHeader headingLevel="h3" title="Who can interact" description="Only allowed users can talk to the agent. Removing someone here does not mute them or remove them from the channel." />
    {editing && <p className="muted">Save or cancel binding edits before changing access here. The manual allowed-users field remains available in the editor.</p>}
    {binding.allowedUsers.length === 0 && <p className="muted">No users are allowed yet.</p>}
    <ul className="binding-user-list" aria-label="Configured access">
      {binding.allowedUsers.map((user) => <li key={user.nativeUserId}>
        <span><strong>{user.displayName || user.nativeUserId}</strong>{user.displayName && <small>{user.nativeUserId}</small>}</span>
        <label className="checkbox-label"><input type="checkbox" aria-label={`Allow ${user.displayName || user.nativeUserId}`}
          checked={user.enabled} disabled={accessDisabled} onChange={(event) => void changeAccess(user.nativeUserId, user.displayName, event.target.checked)} /><span>Allowed</span></label>
        <button type="button" disabled={accessDisabled} aria-label={`Remove access entry for ${user.displayName || user.nativeUserId}`}
          onClick={() => void removeEntry(user.nativeUserId)}>Remove</button>
      </li>)}
    </ul>
    {account.type === 'cloak' && binding.nativeScopeId && <ChannelMemberSearch accountId={account.id} accountRevision={account.revision} scopeId={binding.nativeScopeId}
      channelId={binding.nativeConversationId} disabled={accessDisabled} active={active && account.enabled && accountAuthenticationReady(account)} request={request} onSelect={addMember} />}
    {binding.channelMode === 'voice' && account.type === 'cloak' && <section className="binding-voice-roster" aria-labelledby="binding-voice-users-title">
      <WorkspaceSurfaceHeader headingLevel="h4" title="In this voice channel" titleId="binding-voice-users-title"
        actions={<button type="button" disabled={!enabled} onClick={() => setRefresh((value) => value + 1)}>Refresh participants</button>} />
      {!enabled && <p className="muted">Enable the available voice binding and authenticated account to see live participants.</p>}
      {enabled && !rosterError && roster?.key !== key && <p className="muted" role="status">Loading participants…</p>}
      {enabled && roster?.key === key && current === null && <p className="muted">No live voice context is available for this room. Join this voice channel to start live updates.</p>}
      {current && <>
        <p className="muted">{current.participants.length} connected · {current.observedAt ? `observed ${formatDateTime(current.observedAt)}` : 'live session roster'}</p>
        {current.participants.length === 0 && <p className="muted">No participants are currently connected.</p>}
        <ul className="binding-user-list" aria-label="Current voice participants">{current.participants.map((user) => {
          const allowed = binding.allowedUsers.find((entry) => entry.nativeUserId === user.nativeUserId)
          const name = user.displayName || allowed?.displayName || user.nativeUserId
          return <li key={user.nativeUserId}><span><strong>{name}</strong>{name !== user.nativeUserId && <small>{user.nativeUserId}</small>}
            <small>{[user.reconnecting ? 'Reconnecting' : 'Connected', user.serverMuted ? 'Server muted' : user.muted ? 'Muted' : 'Microphone on',
              user.serverDeafened ? 'Server deafened' : user.deafened ? 'Deafened' : null].filter(Boolean).join(' · ')}</small></span>
            <label className="checkbox-label"><input type="checkbox" aria-label={`Allow voice participant ${name}`} checked={allowed?.enabled ?? false}
              disabled={accessDisabled} onChange={(event) => void changeAccess(user.nativeUserId, user.displayName, event.target.checked)} /><span>Allowed</span></label></li>
        })}</ul>
      </>}
    </section>}
    {rosterError && <p className="error" role="status">Live participants unavailable: {rosterError}</p>}
    {accessError && <p className="error" role="alert">{accessError}</p>}
  </section>
}
