import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from 'react'
import { api, ApiError, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import type { Agent } from './appTypes.ts'
import { ConfirmButton, WorkspaceEmptyState, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { bindingActiveMemoryAvailability, type BindingSummarize } from './activeMemory.ts'
import { BindingActiveMemoryField } from './BindingActiveMemoryField.tsx'
import { BindingStopWordsField } from './BindingStopWordsField.tsx'
import { BindingToolsField } from './BindingToolsField.tsx'
import { DEFAULT_VOICE_STOP_PHRASES, decodeBindingToolCatalog, normalizeVoiceStopPhrases, type BindingTool } from './channelManagement.ts'
import { keepFocusInSection } from './focusRestore.ts'
import { Icon } from './icons.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import {
  decodeVoiceConversations, decodeVoiceDevice, decodeVoiceDevices, isVoiceEndSilenceMs, voiceDeviceStatus,
  type VoiceConversation, type VoiceDevice,
  VOICE_END_SILENCE_DEFAULT_MS, VOICE_END_SILENCE_MAX_MS, VOICE_END_SILENCE_MIN_MS, VOICE_END_SILENCE_STEP_MS,
} from './voiceDevices.ts'
import { decodeAgents } from './workspaceContracts.ts'

const VOICE_DEVICES = '/api/devices/voice'
const REFRESH_MS = 15_000

export type VoicePane = { kind: 'voice-list' } | { kind: 'voice-add' } | { kind: 'voice-device'; id: string }

export function useVoiceDevices(request: typeof api, visible: boolean) {
  const [devices, setDevices] = useState<VoiceDevice[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const generation = useRef(0)
  const load = useCallback(async (signal?: AbortSignal) => {
    const current = latestRequestGuard(generation, signal)
    try {
      const result = decodeVoiceDevices(await request<unknown>(VOICE_DEVICES, signal ? { signal } : {}))
      if (!current()) return
      setDevices(result)
      setError(null)
    } catch (failure) {
      if (current()) setError(failureText(failure, 'Voice satellites could not be read.'))
    }
  }, [request])

  useEffect(() => {
    if (!visible) return
    const controller = new AbortController()
    pollWhileVisible(() => load(controller.signal), () => REFRESH_MS, controller.signal)
    return () => controller.abort()
  }, [load, visible])

  const saveDevice = (device: VoiceDevice) => {
    generation.current += 1
    setDevices((current) => {
      const existing = current ?? []
      return existing.some((item) => item.id === device.id)
        ? existing.map((item) => item.id === device.id ? device : item)
        : [...existing, device]
    })
  }
  const forgetDevice = (id: string) => {
    generation.current += 1
    setDevices((current) => current?.filter((item) => item.id !== id) ?? null)
  }
  return { devices, error, load, saveDevice, forgetDevice }
}

export function VoiceDevicesRail({ pane, devices, select }: {
  pane: { kind: string; id?: string }
  devices: VoiceDevice[] | null
  select: (next: VoicePane) => void
}) {
  return <div aria-labelledby="devices-voice-heading" className="devices-rail-group" role="group">
    <h3 className="devices-rail-heading" id="devices-voice-heading">Voice</h3>
    <button aria-current={pane.kind === 'voice-add' ? 'true' : undefined} className="rail-action" onClick={() => select({ kind: 'voice-add' })} type="button">
      <span aria-hidden="true" className="rail-action-icon"><Icon name="plus" /></span>
      <span><strong>Add voice satellite</strong><small>LibreEcho or ESPHome voice</small></span>
      <span aria-hidden="true" className="row-arrow">›</span>
    </button>
    <div className={workspaceClasses.list}>
      <button aria-current={pane.kind === 'voice-list' ? 'true' : undefined} className={workspaceClasses.row} onClick={() => select({ kind: 'voice-list' })} type="button">
        <span><strong>Voice satellites</strong><small>Private voice bindings</small></span>
      </button>
      {devices?.map((device) => <button aria-current={pane.kind === 'voice-device' && pane.id === device.id ? 'true' : undefined} className={workspaceClasses.row} key={device.id} onClick={() => select({ kind: 'voice-device', id: device.id })} type="button">
        <span><strong>{device.name}</strong><small>{voiceDeviceStatus(device).label}</small></span>
      </button>)}
    </div>
  </div>
}

export function voicePaneTitle(pane: VoicePane, devices: VoiceDevice[] | null): string {
  if (pane.kind === 'voice-add') return 'Add voice satellite'
  if (pane.kind === 'voice-device') return devices?.find(device => device.id === pane.id)?.name ?? 'Voice satellite'
  return 'Voice satellites'
}

export function VoiceDevicesContent({ pane, state, request, select, saved, setDirty, openConversation }: {
  pane: VoicePane
  state: ReturnType<typeof useVoiceDevices>
  request: typeof api
  select: (next: VoicePane) => void
  saved: (next: VoicePane) => void
  setDirty: (dirty: boolean) => void
  openConversation?: ((agentId: string, conversationId: string) => void) | undefined
}) {
  const [removing, setRemoving] = useState(false)
  const [actionError, setActionError] = useState<string | null>(null)
  const { devices, error, load, saveDevice, forgetDevice } = state

  async function remove(device: VoiceDevice) {
    setRemoving(true)
    setActionError(null)
    try {
      await request<void>(`${VOICE_DEVICES}/${encodeURIComponent(device.id)}?expectedRevision=${encodeURIComponent(device.revision)}`, { method: 'DELETE' })
      forgetDevice(device.id)
      setDirty(false)
      saved({ kind: 'voice-list' })
    } catch (failure) {
      setActionError(failureText(failure, 'This voice satellite could not be removed.'))
      if (failure instanceof ApiError && (failure.status === 409 || failure.status === 404)) void load()
    } finally {
      setRemoving(false)
    }
  }

  const loadError = error && <div className="error" role="alert"><span>{error}</span><button onClick={keepFocusInSection(load)} type="button">Retry</button></div>
  if (pane.kind === 'voice-add') return <VoiceDeviceForm request={request} setDirty={setDirty} onSave={(item) => { saveDevice(item); saved({ kind: 'voice-device', id: item.id }) }} cancel={() => select({ kind: 'voice-list' })} />
  if (!devices) return <>{loadError}{!error && <p className="muted" role="status">Loading voice satellites…</p>}</>
  if (pane.kind === 'voice-device') {
    const device = devices.find((item) => item.id === pane.id)
    if (!device) return <>{loadError}<WorkspaceEmptyState description="Choose a satellite from the list." title="Voice satellite not found" /></>
    const status = voiceDeviceStatus(device)
    return <>
      {loadError}
      {actionError && <p className="error" role="alert">{actionError}</p>}
      <section className={workspaceClasses.surface} aria-label="Voice satellite status">
        <WorkspaceSurfaceHeader title="Private voice binding" />
        <p><span className={`status-chip ${status.tone}`}>{status.label}</span></p>
        {device.lastError && <p className="error" role="status">{device.lastError}</p>}
        {openConversation && <div className="form-actions"><button onClick={() => openConversation(device.agentId, device.conversationId)} type="button">Open voice transcript</button></div>}
      </section>
      <VoiceDeviceForm device={device} request={request} setDirty={setDirty}
        onSave={(item) => { saveDevice(item); saved({ kind: 'voice-list' }) }} cancel={() => select({ kind: 'voice-list' })}
        reload={load} remove={() => void remove(device)} removing={removing} />
    </>
  }
  return <>
    {loadError}
    {devices.length === 0 ? <WorkspaceEmptyState description="Add a voice satellite to connect a speaker to one of your agents." title="No voice satellites">
      <button type="button" onClick={() => select({ kind: 'voice-add' })}>Set up a satellite</button>
    </WorkspaceEmptyState> : <table className="devices-table">
      <caption className="visually-hidden">Voice satellites and their bindings</caption>
      <thead><tr><th scope="col">Satellite</th><th scope="col">Address</th><th scope="col">Status</th></tr></thead>
      <tbody>{devices.map((device) => {
        const status = voiceDeviceStatus(device)
        return <tr key={device.id}>
          <td data-label="Satellite"><button className="devices-name" onClick={() => select({ kind: 'voice-device', id: device.id })} type="button">{device.name}</button></td>
          <td data-label="Address">{device.host}:{device.port}</td>
          <td data-label="Status"><span className={`status-chip ${status.tone}`}>{status.label}</span></td>
        </tr>
      })}</tbody>
    </table>}
    {devices.length > 0 && <div className="form-actions"><button onClick={() => select({ kind: 'voice-add' })} type="button">Add voice satellite</button></div>}
  </>
}

type VoiceDraft = {
  name: string
  host: string
  encryptionKey: string
  agentId: string
  conversationId: string
  enabled: boolean
  continuousListening: boolean
  requireAgentName: boolean
  endSilenceSeconds: string
  disabledTools: string[] | null
  activeMemory: boolean
  activeMemorySummarize: BindingSummarize
  stopPhrases: string[]
}

function voiceDraft(device?: VoiceDevice): VoiceDraft {
  return {
    name: device?.name ?? '', host: device?.host ?? '', encryptionKey: '', agentId: device?.agentId ?? '',
    conversationId: device?.conversationId ?? '', enabled: device?.enabled ?? false,
    continuousListening: device?.continuousListening ?? false, requireAgentName: device?.requireAgentName ?? false,
    endSilenceSeconds: ((device?.endSilenceMs ?? VOICE_END_SILENCE_DEFAULT_MS) / 1000).toFixed(1),
    disabledTools: device?.disabledTools ?? null, activeMemory: device?.activeMemory ?? false,
    activeMemorySummarize: device?.activeMemorySummarize ?? 'agent',
    stopPhrases: device?.stopPhrases.length ? device.stopPhrases : [...DEFAULT_VOICE_STOP_PHRASES],
  }
}

function ipv4Address(value: string): boolean {
  const octets = value.split('.')
  return octets.length === 4 && octets.every((octet) => /^(0|[1-9][0-9]{0,2})$/u.test(octet) && Number(octet) <= 255)
}

function VoiceDeviceForm({ device, request, setDirty, onSave, cancel, reload, remove, removing = false }: {
  device?: VoiceDevice
  request: typeof api
  setDirty: (dirty: boolean) => void
  onSave: (item: VoiceDevice) => void
  cancel: () => void
  reload?: () => Promise<void>
  remove?: () => void
  removing?: boolean
}) {
  const id = useId()
  const initial = useRef(voiceDraft(device))
  const revision = useRef(device?.revision)
  const [draft, setDraft] = useState(initial.current)
  const [agents, setAgents] = useState<Agent[] | null>(null)
  const [conversations, setConversations] = useState<{ agentId: string; items: VoiceConversation[] } | null>(null)
  const [tools, setTools] = useState<BindingTool[] | null>(null)
  const [toolsError, setToolsError] = useState<string | null>(null)
  const [agentsError, setAgentsError] = useState<string | null>(null)
  const [conversationError, setConversationError] = useState<string | null>(null)
  const [retry, setRetry] = useState(0)
  const [toolsRetry, setToolsRetry] = useState(0)
  const [error, setError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const busy = saving || removing
  const stale = device !== undefined && device.revision !== revision.current
  const dirty = JSON.stringify(draft) !== JSON.stringify(initial.current)

  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    void request<unknown>('/api/agents', { signal }).then(decodeAgents).then((items) => {
      if (!signal.aborted) { setAgents(items); setAgentsError(null) }
    }).catch((failure) => {
      if (!signal.aborted) setAgentsError(failureText(failure, 'Agents could not be read.'))
    })
    return () => controller.abort()
  }, [request, retry])

  const agentId = draft.agentId
  const deviceId = device?.id
  useEffect(() => {
    if (!agentId) return
    const controller = new AbortController()
    const { signal } = controller
    const query = new URLSearchParams({ agentId })
    if (deviceId) query.set('deviceId', deviceId)
    void request<unknown>(`${VOICE_DEVICES}/conversations?${query}`, { signal })
      .then(decodeVoiceConversations)
      .then((items) => {
        if (!signal.aborted) {
          setConversations({ agentId, items })
          setConversationError(null)
        }
      }).catch((failure) => {
        if (!signal.aborted) setConversationError(failureText(failure, 'Conversations could not be read.'))
      })
    return () => controller.abort()
  }, [request, retry, agentId, deviceId])

  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    void request<unknown>(`${VOICE_DEVICES}/tools`, { signal }).then(decodeBindingToolCatalog).then((items) => {
      if (!signal.aborted) { setTools(items); setToolsError(null) }
    }).catch((failure) => {
      if (!signal.aborted) setToolsError(failureText(failure, 'Voice binding tools could not be read.'))
    })
    return () => controller.abort()
  }, [request, toolsRetry])

  const disabledTools = draft.disabledTools ?? tools?.map(tool => tool.name) ?? []
  const availableConversations = conversations?.agentId === agentId ? conversations.items : null
  const agentExists = agents?.some(agent => agent.id === agentId) ?? false
  const conversationExists = availableConversations?.some(item => item.id === draft.conversationId) ?? false
  const oldConversationMissing = draft.conversationId && availableConversations && !conversationExists
  const canSaveConversation = conversationExists || (oldConversationMissing && !draft.enabled &&
    agentId === device?.agentId && draft.conversationId === device.conversationId)

  function update(next: Partial<VoiceDraft>) {
    const value = { ...draft, ...next }
    setDraft(value)
    setDirty(JSON.stringify(value) !== JSON.stringify(initial.current))
  }

  function chooseAgent(next: string) {
    setConversationError(null)
    setConversations(null)
    update({ agentId: next, conversationId: '' })
  }

  function reloadBinding() {
    if (!device || busy) return
    initial.current = voiceDraft(device)
    revision.current = device.revision
    setDraft(initial.current)
    setError(null)
    setConversationError(null)
    setDirty(false)
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy || stale) return
    setError(null)
    const name = draft.name.trim()
    const host = draft.host.trim()
    const encryptionKey = draft.encryptionKey.trim()
    const endSilenceMs = Number(draft.endSilenceSeconds) * 1000
    if (!name || !ipv4Address(host)) { setError('Enter a name and a valid IPv4 address.'); return }
    if (!agentExists || !canSaveConversation) { setError('Choose an agent and a private conversation.'); return }
    if (!isVoiceEndSilenceMs(endSilenceMs)) { setError('Enter 0.5 to 5.0 seconds of silence in increments of 0.1 seconds.'); return }
    if ((!device?.hasEncryptionKey || encryptionKey) && !/^[A-Za-z0-9+/]{43}=$/u.test(encryptionKey)) {
      setError('Enter the 32-byte ESPHome encryption key shown on the satellite.'); return
    }
    if (!tools && !device) { setError('Load the tool list before adding a satellite.'); return }
    let stopPhrases: string[]
    try { stopPhrases = normalizeVoiceStopPhrases(draft.stopPhrases, '') }
    catch (failure) { setError(failureText(failure, 'The stop words are invalid.')); return }
    const memoryAvailable = bindingActiveMemoryAvailability({ multiUser: false, allowMemoryLookups: false, disabledTools }).available
    setSaving(true)
    try {
      const path = device ? `${VOICE_DEVICES}/${encodeURIComponent(device.id)}` : VOICE_DEVICES
      const returned = decodeVoiceDevice(await request<unknown>(path, jsonRequest({
        name, host, port: 6053, agentId, conversationId: draft.conversationId, enabled: draft.enabled,
        continuousListening: draft.continuousListening, requireAgentName: draft.requireAgentName, endSilenceMs,
        disabledTools, activeMemory: draft.activeMemory && memoryAvailable,
        activeMemorySummarize: draft.activeMemorySummarize, stopPhrases,
        ...(revision.current ? { expectedRevision: revision.current } : {}),
        ...(encryptionKey ? { encryptionKey } : {}),
      }, device ? 'PUT' : 'POST')))
      if (device && returned.id !== device.id) throw new Error('The wrong voice satellite was returned.')
      setDirty(false)
      onSave(returned)
    } catch (failure) {
      setError(failureText(failure, 'The voice binding could not be saved.'))
      if (failure instanceof ApiError && failure.status === 409) {
        setRetry(current => current + 1)
        void reload?.()
      }
    } finally {
      setSaving(false)
    }
  }

  return <section className={workspaceClasses.surface} aria-label="Voice binding settings">
    <WorkspaceSurfaceHeader description="Use the satellite’s ESPHome voice mode and encryption key. By default, the satellite detects its wake word locally." title={device ? 'Edit voice binding' : 'New private voice binding'} />
    <form aria-busy={busy} className={`${workspaceClasses.form} channel-binding-form`} onSubmit={(event) => void submit(event)}>
      <label><span>Name</span><input disabled={busy} maxLength={80} required value={draft.name} onChange={(event) => update({ name: event.target.value })} /></label>
      <label><span>IPv4 address</span><input aria-describedby={`${id}-host-help`} aria-label="IPv4 address" autoCapitalize="none" disabled={busy} maxLength={15} placeholder="192.168.1.50" required spellCheck={false} value={draft.host} onChange={(event) => update({ host: event.target.value })} /><small id={`${id}-host-help`}>The address must be on a private LAN approved by this Harness’s operator. ESPHome uses port 6053.</small></label>
      <label><span>ESPHome encryption key</span><input aria-describedby={`${id}-key-help`} aria-label="ESPHome encryption key" autoComplete="new-password" disabled={busy} maxLength={44} required={!device?.hasEncryptionKey} spellCheck={false} type="password" value={draft.encryptionKey} onChange={(event) => update({ encryptionKey: event.target.value })} /><small id={`${id}-key-help`}>{device?.hasEncryptionKey ? 'Leave blank to keep the saved key.' : 'Copy the key from the satellite’s ESPHome settings.'}</small></label>
      <label><span>Agent</span><select aria-label="Agent" disabled={busy || agents === null || agents.length === 0} required value={agentId} onChange={(event) => chooseAgent(event.target.value)}>
        <option value="">Choose an agent</option>
        {agentId && !agentExists && <option value={agentId}>Saved agent (unavailable)</option>}
        {agents?.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
      </select></label>
      {!agentsError && agents?.length === 0 && <p className="muted" role="status">Create an agent in Agents, then start a private conversation in Chat.</p>}
      <label><span>Private conversation</span><select aria-describedby={`${id}-conversation-help`} aria-label="Private conversation" disabled={busy || !agentExists || !availableConversations} required value={draft.conversationId} onChange={(event) => update({ conversationId: event.target.value })}>
        <option value="">Choose a conversation</option>
        {oldConversationMissing && <option value={draft.conversationId}>Saved conversation (unavailable)</option>}
        {availableConversations?.map(item => <option key={item.id} value={item.id}>{item.title}</option>)}
      </select><small id={`${id}-conversation-help`}>{availableConversations?.length === 0
        ? 'This agent has no available private conversations. Create one in Chat.'
        : 'The conversation sets the provider, model and thinking level. You can create a private conversation in Chat.'}</small></label>
      {(agentsError || conversationError) && <div className="error channel-provider-selection-error" role="alert"><span>{agentsError ?? conversationError}</span><button onClick={() => setRetry(current => current + 1)} type="button">Retry</button></div>}
      <label className="checkbox-label"><input aria-describedby={`${id}-continuous-help`} aria-label="Continuous listening" checked={draft.continuousListening} disabled={busy} role="switch" type="checkbox" onChange={(event) => update({
        continuousListening: event.target.checked,
        requireAgentName: event.target.checked && draft.requireAgentName,
      })} /><span>Continuous listening<small id={`${id}-continuous-help`}>With continuous listening on, an unmuted Echo streams room audio to Harness while this binding is enabled. Harness sends detected speech to the configured transcription provider. On LibreEcho 0.14.6, enable Server-side wake by setting <code>esphome_server_wake</code> to <code>true</code> in the Echo’s <code>web-config.json</code>.</small></span></label>
      {draft.continuousListening && <label className="checkbox-label"><input aria-describedby={`${id}-agent-name-help`} aria-label="Only respond when addressed by name" checked={draft.requireAgentName} disabled={busy} type="checkbox" onChange={(event) => update({ requireAgentName: event.target.checked })} /><span>Only respond when addressed by name<small id={`${id}-agent-name-help`}>During continuous listening, address the selected agent by name to start a turn. With this filter off, any detected speech can start a turn.</small></span></label>}
      <label><span>End-of-speech silence (seconds)</span>
        <input aria-describedby={`${id}-end-silence-help`} aria-label="End-of-speech silence (seconds)" disabled={busy} inputMode="decimal"
          max={VOICE_END_SILENCE_MAX_MS / 1000} min={VOICE_END_SILENCE_MIN_MS / 1000} required step={VOICE_END_SILENCE_STEP_MS / 1000}
          type="number" value={draft.endSilenceSeconds} onChange={(event) => update({ endSilenceSeconds: event.target.value })} />
        <small id={`${id}-end-silence-help`}>Wait this long after speech stops before submitting it. Applies after the wake word and during continuous listening.</small>
      </label>
      <BindingStopWordsField agentName="" disabled={busy} help="Say one of these on its own to stop a voice request. Use the satellite’s cancel control to interrupt playback. The default phrase is “stop”." phrases={draft.stopPhrases} onChange={(stopPhrases) => update({ stopPhrases })} />
      <BindingToolsField requiredForCreation={!device} disabled={disabledTools} error={toolsError} help="Choose which tools the agent can use on this binding. Anyone within microphone range can speak to the agent. The conversation’s settings control MCP tools." onChange={(next) => update({ disabledTools: next })} readOnly={busy} retry={() => setToolsRetry(current => current + 1)} tools={tools} />
      <BindingActiveMemoryField activeMemory={draft.activeMemory} allowMemoryLookups={false} disabled={busy} disabledTools={disabledTools} multiUser={false} onChange={update} summarize={draft.activeMemorySummarize} />
      <label className="checkbox-label"><input checked={draft.enabled} disabled={busy} type="checkbox" onChange={(event) => update({ enabled: event.target.checked })} /><span>Binding enabled</span></label>
      {error && <p className="error" role="alert">{error}</p>}
      {stale && <p className="error" role="status">The saved binding changed. Reload it before saving again.</p>}
      <div className="workspace-toolbar">
        <button disabled={busy || stale || !agentExists || !canSaveConversation || (!device && !tools)} type="submit">{saving ? 'Saving…' : 'Save binding'}</button>
        <button disabled={busy} onClick={cancel} type="button">Cancel</button>
        {stale && (dirty
          ? <ConfirmButton confirmLabel="Confirm binding reload" disabled={busy} message="Reload the saved binding and discard your unsaved changes?" onConfirm={reloadBinding}>Reload binding</ConfirmButton>
          : <button disabled={busy} onClick={reloadBinding} type="button">Reload binding</button>)}
        {device && remove && <ConfirmButton className="danger-button" confirmLabel={`Confirm remove ${device.name}`} disabled={busy || stale} label={`Remove ${device.name}`} message={`Remove ${device.name} and stop its voice binding? Its conversation remains in Chat.`} onConfirm={remove}>Remove</ConfirmButton>}
      </div>
    </form>
  </section>
}
