// Spec 3.1: registered companions, adding a computer, and removing one.
import { Fragment, useCallback, useEffect, useId, useLayoutEffect, useRef, useState, type FormEvent } from 'react'
import { api, ApiError, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import {
  ConfirmButton,
  CountBadge,
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceEmptyState,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import {
  ARCH_DESKTOPS,
  decodeCreatedSetup,
  decodeDeviceList,
  decodeDeviceSupport,
  decodeDeviceUsage,
  deviceDisplayName,
  deviceProblems,
  deviceStatus,
  deviceUsageSummary,
  deviceUsageTotal,
  lastSeenLabel,
  platformLabel,
  setupDownloadPath,
  setupIsUsable,
  setupRunInstructions,
  setupStateLabel,
  targetKey,
  targetNames,
  targetSizeLabel,
  updateLabel,
  type CompanionDevice,
  type CreatedSetup,
  type DeviceList,
  type DeviceSupport,
  type DeviceUsage,
  type PendingSetup,
} from './devices.ts'
import {
  approvedFolderOriginLabels,
  approvedFoldersBody,
  approvedFoldersFailure,
  approvedFoldersPath,
  checkApprovedFolder,
  folderExample,
  readApprovedFolders,
  type DeviceApprovedFolders,
} from './approvedFolders.ts'
import { rootCertificatePath } from './httpsAutomation.ts'
import { Icon } from './icons.tsx'
import { sessionResourceUrl } from './sessionTransport.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'
import { SshContent, SshRail, sshPaneTitle, useSshInventory, type SshPane } from './SshViews.tsx'
import { useVoiceDevices, VoiceDevicesContent, VoiceDevicesRail, voicePaneTitle, type VoicePane } from './VoiceDevicesView.tsx'
import { formatDateTime } from './dateTime.ts'
import { focusableByScript, keepFocusAfterDialog, keepFocusInSection, keepingFocus, rememberFocus } from './focusRestore.ts'

type DeviceSnapshot = DeviceList & { generation: number }

type Pane = { kind: 'list' } | { kind: 'add' } | { kind: 'device'; id: string } | SshPane | VoicePane

const isSshPane = (pane: Pane): pane is SshPane => pane.kind === 'ssh-keys' || pane.kind === 'ssh-add' || pane.kind === 'ssh-host'
const isVoicePane = (pane: Pane): pane is VoicePane => pane.kind === 'voice-list' || pane.kind === 'voice-add' || pane.kind === 'voice-device'

// Status settles quickly while a setup is being downloaded and run.
const ADD_POLL_MS = 3_000
const LIST_POLL_MS = 15_000

const when = (value: string | null, none = 'Not reported'): string => value ? formatDateTime(value) : none

const removalMessage = (name: string) =>
  `Remove ${name}? It can no longer connect or renew, and any work on it is cancelled. Conversations, bindings and cron jobs set to it keep pointing at it and fail until changed. This does not uninstall the companion or remove trust from that computer; adding it again makes a new device.`

/** `openHttpsSettings` is null for a User, who has no Settings to be sent to. `openConversation` shows a conversation in Chat. */
export function DevicesView({ openHttpsSettings, openConversation, request = api }: {
  openHttpsSettings: (() => void) | null
  openConversation?: (agentId: string, conversationId: string) => void
  request?: typeof api
}) {
  const [list, setList] = useState<DeviceSnapshot | null>(null)
  const [support, setSupport] = useState<DeviceSupport | null>(null)
  const [listError, setListError] = useState<string | null>(null)
  const [supportError, setSupportError] = useState<string | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)
  const [pane, setPaneNow] = useState<Pane>({ kind: 'list' })
  // Ask before another pane replaces a half-written device configuration.
  const formDirty = useRef(false)
  // Asynchronous completions may update the inventory after navigation. Only the
  // originating pane may clear its draft guard or move to a different pane.
  const paneRef = useRef(pane)
  useLayoutEffect(() => { paneRef.current = pane }, [pane])
  const setFormDirty = useCallback((dirty: boolean) => {
    if (paneRef.current === pane) formDirty.current = dirty
  }, [pane])
  const { confirmDiscard, dialog: discardDialog, dismiss: dismissDiscard } = useDiscardConfirmation()
  // Leaving Devices unmounts the form: the shell asks the same question as a pane switch does, in place of one still open.
  useLeaveGuard(() => formDirty.current, dismissDiscard)
  const setPane = (next: Pane) => {
    if (paneRef.current !== pane) return
    if (pane.kind === next.kind && (!('id' in pane) || ('id' in next && pane.id === next.id))) return
    if (formDirty.current) keepFocusAfterDialog()
    confirmDiscard(formDirty.current, () => { formDirty.current = false; setPaneNow(next) })
  }
  const [removing, setRemoving] = useState<string | null>(null)
  const listGeneration = useRef(0)
  const supportGeneration = useRef(0)
  const ssh = useSshInventory(request)
  const voicePane = isVoicePane(pane) ? pane : null
  const voice = useVoiceDevices(request, voicePane !== null)

  const loadList = useCallback(async (signal?: AbortSignal) => {
    const isCurrent = latestRequestGuard(listGeneration, signal)
    try {
      const loaded = decodeDeviceList(await request<unknown>('/api/devices', signal ? { signal } : {}))
      if (!isCurrent()) return
      setList({ ...loaded, generation: listGeneration.current })
      setListError(null)
    } catch (failure) {
      if (isCurrent()) setListError(failureText(failure, 'The device list could not be read.'))
    }
  }, [request])

  const loadSupport = useCallback(async (signal?: AbortSignal) => {
    const isCurrent = latestRequestGuard(supportGeneration, signal)
    try {
      const loaded = decodeDeviceSupport(await request<unknown>('/api/devices/support', signal ? { signal } : {}))
      if (!isCurrent()) return
      setSupport(loaded)
      setSupportError(null)
    } catch (failure) {
      if (isCurrent()) setSupportError(failureText(failure, 'Device support could not be read.'))
    }
  }, [request])

  useEffect(() => {
    const controller = new AbortController()
    void loadSupport(controller.signal)
    pollWhileVisible(() => loadList(controller.signal), () => paneRef.current.kind === 'add' ? ADD_POLL_MS : LIST_POLL_MS, controller.signal)
    return () => controller.abort()
  }, [loadList, loadSupport])

  async function remove(id: string, enrollmentId?: string) {
    // The removed device's controls go with it: focus then goes to the rail's All devices row, or, at phone width
    // where the rail is hidden, to the pane that now lists the devices.
    const restoreFocus = rememberFocus(() => {
      const all = document.querySelector<HTMLElement>('[data-devices-all]')
      return all && all.offsetParent !== null ? all : focusableByScript(document.querySelector<HTMLElement>('section[aria-labelledby="devices-content-title"]'))
    })
    setRemoving(id)
    setActionError(null)
    try {
      const device = `/api/devices/${encodeURIComponent(id)}`
      await request<void>(enrollmentId === undefined ? device : `${device}/enrollments/${encodeURIComponent(enrollmentId)}`, { method: 'DELETE' })
      setPaneNow((current) => current.kind === 'device' && current.id === id ? { kind: 'list' } : current)
    } catch (failure) {
      setActionError(failureText(failure, 'This could not be removed.'))
    } finally {
      setRemoving(null)
      await loadList()
      restoreFocus()
    }
  }

  const devices = list?.devices ?? []
  const shownDevice = pane.kind === 'device' ? devices.find((device) => device.id === pane.id) ?? null : null
  const now = Date.now()
  const sshPane = isSshPane(pane) ? pane : null
  const showSetup = () => {
    setPane({ kind: 'add' })
    void loadSupport()
  }
  const setupUnavailable = support && (!support.available || support.targets.length === 0)
  return <>{discardDialog}<WorkspaceFrame
    feedback={!sshPane && !voicePane && (listError || supportError || actionError) && <>
      {actionError && <div className="error workspace-feedback" role="alert">
        <span>{actionError}</span>
        <button type="button" onClick={keepFocusInSection(async () => setActionError(null))}>Dismiss</button>
      </div>}
      {listError && <div className="error workspace-feedback" role="alert">
        <span>{listError}</span>
        <button onClick={keepFocusInSection(loadList)} type="button">Retry device list</button>
      </div>}
      {supportError && <div className="error workspace-feedback" role="alert">
        <span>{supportError}</span>
        <button onClick={keepFocusInSection(loadSupport)} type="button">Retry setup check</button>
      </div>}
    </>}
    labelledBy="devices-title"
    railLabel="Devices"
    view="devices"
    rail={<WorkspaceRail label="Devices">
      <WorkspaceHeader actions={<CountBadge count={devices.length} label={`${devices.length} ${devices.length === 1 ? 'device' : 'devices'}`} />} eyebrow="Companions" title="Devices" titleId="devices-title" />
      <button aria-current={pane.kind === 'add' ? 'true' : undefined} className="rail-action" onClick={showSetup} type="button">
        <span aria-hidden="true" className="rail-action-icon"><Icon name="plus" /></span>
        <span><strong>Add device</strong><small>{setupUnavailable ? 'Setup unavailable · View details' : 'Installer or registration file'}</small></span>
        <span aria-hidden="true" className="row-arrow">›</span>
      </button>
      <div className={workspaceClasses.list}>
        <button aria-current={pane.kind === 'list' ? 'true' : undefined} className={workspaceClasses.row} data-devices-all onClick={() => setPane({ kind: 'list' })} type="button">
          <span><strong>All devices</strong><small>Status and versions</small></span>
        </button>
        {devices.map((device) => <button aria-current={pane.kind === 'device' && pane.id === device.id ? 'true' : undefined} className={workspaceClasses.row} key={device.id} onClick={() => setPane({ kind: 'device', id: device.id })} type="button">
          <span><strong>{deviceDisplayName(device)}</strong><small>{deviceStatus(device, support).label} · {platformLabel(device.platform)}</small></span>
        </button>)}
      </div>
      <SshRail inventory={ssh.inventory} pane={pane} select={setPane} />
      <VoiceDevicesRail devices={voice.devices} pane={pane} select={setPane} />
    </WorkspaceRail>}
  >
    <WorkspaceContent labelledBy="devices-content-title">
      <WorkspaceHeader
        eyebrow={sshPane ? 'SSH' : voicePane ? 'Voice' : 'Devices'}
        title={sshPane ? sshPaneTitle(sshPane, ssh.inventory) : voicePane ? voicePaneTitle(voicePane, voice.devices) : pane.kind === 'add' ? 'Add device' : shownDevice ? deviceDisplayName(shownDevice) : 'All devices'}
        titleId="devices-content-title"
        meta={pane.kind === 'list' ? devices.length ? 'Computers running the Harness companion. Select a device name for details.' : 'Computers running the Harness companion.' : pane.kind === 'ssh-keys' ? 'Keys Harness signs in to your SSH hosts with.' : undefined}
      />
      <WorkspaceBody className="settings-body devices-body">
        {sshPane && <SshContent pane={sshPane} request={request} select={setPane} setDirty={setFormDirty} state={ssh} />}
        {voicePane && <VoiceDevicesContent key={voicePane.kind === 'voice-device' ? voicePane.id : voicePane.kind}
          openConversation={openConversation} pane={voicePane} request={request}
          saved={(next) => setPaneNow((current) => current === voicePane ? next : current)}
          select={setPane} setDirty={setFormDirty} state={voice} />}
        {pane.kind === 'list' && <>
          <UnavailableNotice openHttpsSettings={openHttpsSettings} support={support} />
          {!list && !listError && <p className="muted" role="status">Loading devices…</p>}
          {list && devices.length === 0 && <>
            {support?.available && !support.targets.length && <p className="muted" role="status">{support.payloadProblem || 'This Harness carries no companion packages.'}</p>}
            <WorkspaceEmptyState headingLevel="h3"
              title={support?.available && support.targets.length ? 'No devices registered' : 'Other connections'}
              description={support?.available && support.targets.length
                ? 'Install the companion to run tools on a computer. SSH hosts and voice satellites work separately.'
                : 'SSH hosts and voice satellites do not need a companion.'}>
              <div className="devices-empty-actions">
                {support?.available && support.targets.length > 0 && <button type="button" onClick={showSetup}>Add device</button>}
                <button className="secondary-button" type="button" onClick={() => setPane({ kind: 'ssh-keys' })}>Manage SSH keys</button>
                <button className="secondary-button" type="button" onClick={() => setPane({ kind: 'voice-list' })}>Manage voice satellites</button>
              </div>
            </WorkspaceEmptyState>
          </>}
          {devices.length > 0 && <DeviceTable devices={devices} now={now} openDevice={(id) => setPane({ kind: 'device', id })} remove={(id) => void remove(id)} removing={removing} support={support} />}
        </>}
        {pane.kind === 'device' && (shownDevice
          ? <DeviceDetails key={shownDevice.id} device={shownDevice} now={now} openConversation={openConversation} remove={(id) => void remove(id)} removing={removing} request={request} support={support} />
          : list && <WorkspaceEmptyState description="It was removed. Choose another from the list." title="Device not found" />)}
        {/* The banner above says why, with Retry, when it was never read. */}
        {pane.kind === 'add' && (support || !supportError) && <AddDevice
          now={now}
          openHttpsSettings={openHttpsSettings}
          list={list}
          listError={listError}
          refresh={() => { void loadList(); void loadSupport(); return listGeneration.current }}
          discardSetup={(setup) => void remove(setup.deviceId, setup.enrollmentId)}
          removing={removing}
          request={request}
          support={support}
        />}
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame></>
}

function UnavailableNotice({ support, openHttpsSettings }: { support: DeviceSupport | null; openHttpsSettings: (() => void) | null }) {
  if (!support || support.available) return null
  const fixable = support.code === 'hostname_missing' || support.code === 'companion_hostname_missing'
  const description = fixable && !openHttpsSettings
    ? 'An Administrator needs to finish this Harness’s HTTPS setup first.'
    : support.reason ?? 'Devices are not available on this Harness.'
  return <section aria-labelledby="devices-unavailable-title" className={`${workspaceClasses.surface} devices-notice`}>
    <WorkspaceSurfaceHeader description={description} title="Devices are unavailable" titleId="devices-unavailable-title" />
    {fixable && <>
      <p className="muted">Registered devices cannot reach Harness until this is set.</p>
      {openHttpsSettings && <div className="form-actions"><button onClick={openHttpsSettings} type="button">Open Settings → HTTPS</button></div>}
    </>}
  </section>
}

function DeviceTable({ devices, now, support, openDevice, remove, removing }: {
  devices: CompanionDevice[]
  now: number
  support: DeviceSupport | null
  openDevice: (id: string) => void
  remove: (id: string) => void
  removing: string | null
}) {
  return <table className="devices-table">
    <caption className="visually-hidden">Registered devices</caption>
    <thead><tr><th scope="col">Device</th><th scope="col">Platform</th><th scope="col">Status</th><th scope="col">Last seen</th><th scope="col">Registered</th><th scope="col">Companion</th><th scope="col"><span className="visually-hidden">Actions</span></th></tr></thead>
    <tbody>
      {devices.map((device) => {
        const name = deviceDisplayName(device)
        const status = deviceStatus(device, support)
        const problems = deviceProblems(device, now)
        return <tr key={device.id}>
          <td data-label="Device">
            <button className="devices-name" onClick={() => openDevice(device.id)} type="button">{name}</button>
            {device.nodeLabel !== name && <small className="muted"> {device.nodeLabel}</small>}
            {problems.map((problem) => <small className="devices-problem" key={problem}>{problem}</small>)}
          </td>
          <td data-label="Platform">{platformLabel(device.platform)}</td>
          <td data-label="Status"><span className={`status-chip ${status.tone}`}>{status.label}</span></td>
          <td data-label="Last seen">{lastSeenLabel(device)}</td>
          <td data-label="Registered">{when(device.registeredAt)}</td>
          <td data-label="Companion">{updateLabel(device)}</td>
          <td data-label="Actions" className="devices-actions">
            <ConfirmButton className="danger-button" confirmLabel={`Confirm remove ${name}`} disabled={removing !== null} label={`Remove ${name}`} message={removalMessage(name)} onConfirm={() => remove(device.id)}>Remove</ConfirmButton>
          </td>
        </tr>
      })}
    </tbody>
  </table>
}

function DeviceDetails({ device, now, support, remove, removing, request, openConversation }: {
  device: CompanionDevice
  now: number
  support: DeviceSupport | null
  remove: (id: string) => void
  removing: string | null
  request: typeof api
  openConversation: ((agentId: string, conversationId: string) => void) | undefined
}) {
  const name = deviceDisplayName(device)
  // Read with the details, and again when the device changes: the removal confirmation names what would be left behind.
  const [usage, setUsage] = useState<DeviceUsage | null>(null)
  const [usageError, setUsageError] = useState<string | null>(null)
  const loadUsage = useCallback(async (signal?: AbortSignal) => {
    try {
      const loaded = decodeDeviceUsage(await request<unknown>(`/api/devices/${encodeURIComponent(device.id)}/usage`, signal ? { signal } : {}))
      if (!signal?.aborted) { setUsage(loaded); setUsageError(null) }
    } catch (failure) {
      if (!signal?.aborted) setUsageError(failureText(failure, 'What uses this device could not be read.'))
    }
  }, [device.id, request])
  useEffect(() => {
    setUsage(null)
    setUsageError(null)
    const controller = new AbortController()
    void loadUsage(controller.signal)
    return () => controller.abort()
  }, [loadUsage])
  const left = usage ? deviceUsageSummary(usage) : null
  const removal = left ? `${removalMessage(name)} Now set to it: ${left}.` : removalMessage(name)
  const status = deviceStatus(device, support)
  const problems = deviceProblems(device, now)
  return <>
    <section aria-labelledby="device-status-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader actions={<span className={`status-chip ${status.tone}`}>{status.label}</span>} description={`Last seen: ${lastSeenLabel(device)}`} title="Status" titleId="device-status-title" />
      {problems.map((problem) => <p className="devices-problem" key={problem} role="alert">{problem}</p>)}
      <dl className="https-certificate-details">
        <div><dt>Node name</dt><dd>{device.nodeLabel}</dd></div>
        <div><dt>Platform</dt><dd>{platformLabel(device.platform, device.architecture)}{device.osVersion ? ` · ${device.osVersion}` : ''}</dd></div>
        <div><dt>Registered</dt><dd>{when(device.registeredAt)}</dd></div>
        <div><dt>Companion</dt><dd>{updateLabel(device)}</dd></div>
        <div><dt>Agent</dt><dd>{device.agentStopped ? 'Stopped by a person on that computer' : device.online ? 'Accepting work' : 'Offline'}</dd></div>
        <div><dt>Desktop</dt><dd>{device.desktop ? `${device.desktop.ready ? 'Ready' : 'Not ready'}${device.desktop.backend ? ` · ${device.desktop.backend}` : ''}${device.desktop.reason ? ` · ${device.desktop.reason}` : ''}` : 'Reported while online'}</dd></div>
        <div><dt>Capabilities</dt><dd>{device.capabilities.length > 0 ? device.capabilities.join(', ') : 'Reported while online'}</dd></div>
      </dl>
    </section>
    <section aria-labelledby="device-usage-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader description="What is set to run its tools on this device. Removing the device changes none of them: their tool calls fail until each is set to another node."
        title="Used by" titleId="device-usage-title" />
      {usageError && <div className="error" role="alert"><span>{usageError}</span><button onClick={keepFocusInSection(loadUsage)} type="button">Retry</button></div>}
      {!usage && !usageError && <p className="muted" role="status">Loading…</p>}
      {usage && deviceUsageTotal(usage) === 0 && <p className="muted">Nothing is set to this device. A conversation, channel binding or cron job uses it once its node is set to {device.nodeLabel}.</p>}
      {usage && deviceUsageTotal(usage) > 0 && <dl className="https-certificate-details device-usage">
        {usage.conversations.count > 0 && <div><dt>Conversations ({usage.conversations.count})</dt><dd><ul>
          {usage.conversations.items.map((item) => <li key={item.id}>{openConversation
            ? <button className="devices-name" onClick={() => openConversation(item.agentId, item.id)} type="button">{item.title}</button> : item.title}</li>)}
          {usage.conversations.count > usage.conversations.items.length && <li className="muted">and {usage.conversations.count - usage.conversations.items.length} more</li>}
        </ul></dd></div>}
        {usage.bindings.count > 0 && <div><dt>Channel bindings ({usage.bindings.count})</dt><dd><ul>
          {usage.bindings.items.map((item) => <li key={item.id}>{item.name}</li>)}
          {usage.bindings.count > usage.bindings.items.length && <li className="muted">and {usage.bindings.count - usage.bindings.items.length} more</li>}
          <li><a href="#/channel-bindings">Open Channel Bindings</a></li>
        </ul></dd></div>}
        {usage.cronJobs.count > 0 && <div><dt>Cron jobs ({usage.cronJobs.count})</dt><dd><ul>
          {usage.cronJobs.items.map((item) => <li key={item.id}>{item.conversationTitle}<small className="muted"> · {item.prompt}</small></li>)}
          {usage.cronJobs.count > usage.cronJobs.items.length && <li className="muted">and {usage.cronJobs.count - usage.cronJobs.items.length} more</li>}
          <li><a href="#/cron">Open Cron</a></li>
        </ul></dd></div>}
      </dl>}
    </section>
    {device.state === 'active' && <ApprovedFolders device={device} key={device.id} request={request} />}
    <section aria-labelledby="device-diagnostics-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader description="Renewal, trust and address evidence this device has reported." title="Diagnostics" titleId="device-diagnostics-title" />
      <dl className="https-certificate-details">
        <div><dt>Device ID</dt><dd><code>{device.id}</code></dd></div>
        <div><dt>Certificate</dt><dd>{device.certificate.serial ? <><code>{device.certificate.serial}</code> · expires {when(device.certificate.notAfter)}{device.certificate.generation !== null ? ` · CA generation ${device.certificate.generation}` : ''}</> : 'None issued'}</dd></div>
        <div><dt>Trust generation</dt><dd>{device.trust.generation ?? 'Not reported'}</dd></div>
        <div><dt>Successor root installed</dt><dd>{device.trust.successorRootInstalled !== null ? `Generation ${device.trust.successorRootInstalled}` : 'None'}</dd></div>
        <div><dt>Successor credential in use</dt><dd>{device.trust.successorCredentialInUse !== null ? `Generation ${device.trust.successorCredentialInUse}` : 'None'}</dd></div>
        <div><dt>Server certificate seen</dt><dd>{device.serverCertificate.serial ? <><code>{device.serverCertificate.serial}</code> · expires {when(device.serverCertificate.notAfter)}</> : 'Not reported'}</dd></div>
        <div><dt>Companion address in use</dt><dd>{device.companionUrlAcknowledged ?? 'Not reported'}</dd></div>
      </dl>
    </section>
    <section className="danger-zone">
      <div><strong>Remove registration</strong><p>Revokes this device’s identity. The companion stays installed on that computer, with its trust, and shows that it was removed.{left && <> Still set to it: {left} (listed under Used by); they fail until changed.</>}</p></div>
      <ConfirmButton className="danger-button" confirmLabel={`Confirm remove ${name}`} disabled={removing !== null} label={`Remove ${name}`} message={removal} onConfirm={() => remove(device.id)}>Remove registration</ConfirmButton>
    </section>
  </>
}

/** Devices → device → Approved folders (docs/design/device-protections.md): deletes inside them run without asking. */
function ApprovedFolders({ device, request }: { device: CompanionDevice; request: typeof api }) {
  const id = useId()
  const [state, setState] = useState<DeviceApprovedFolders | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [draft, setDraft] = useState('')
  const [fieldError, setFieldError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [saveError, setSaveError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const lifetime = useRef<AbortController | null>(null)
  const field = useRef<HTMLInputElement>(null)
  const name = deviceDisplayName(device)

  const load = useCallback(async (): Promise<boolean> => {
    const signal = lifetime.current?.signal
    setLoadError(null)
    try {
      const loaded = readApprovedFolders(await request<unknown>(approvedFoldersPath(device.id), signal ? { signal } : {}), device.id)
      if (!signal?.aborted) setState(loaded)
      return !signal?.aborted
    } catch (failure) {
      if (!signal?.aborted) setLoadError(failureText(failure, 'The approved folders could not be read.'))
      return false
    }
  }, [device.id, request])

  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    void load()
    return () => controller.abort()
  }, [load])

  /**
   * Saves the whole list (PUT replaces it) if it is still at the revision it was read at; the answer is the list as
   * stored. A list that changed meanwhile (a confirmation may have added a folder) is reloaded instead, and the change
   * is not made; a refused folder is named.
   */
  const save = keepingFocus(async (current: DeviceApprovedFolders, next: string[], done: string, adding: string | null = null): Promise<boolean> => {
    const signal = lifetime.current?.signal
    setSaving(true); setSaveError(null); setNotice(null)
    try {
      const saved = readApprovedFolders(await request<unknown>(approvedFoldersPath(device.id),
        { ...jsonRequest(approvedFoldersBody(current, next), 'PUT'), ...(signal ? { signal } : {}) }), device.id)
      if (signal?.aborted) return false
      setState(saved)
      setNotice(done)
      return true
    } catch (failure) {
      if (signal?.aborted) return false
      const refused = failure instanceof ApiError ? approvedFoldersFailure(failure.status, failure.code, failure.details, next, adding) : null
      if (refused?.stale) {
        const reloaded = await load()
        if (!signal?.aborted) setSaveError(reloaded
          ? 'The approved folders changed since they were shown (a confirmation may have added one). The current list is shown now; nothing was saved, so make the change again.'
          : 'The approved folders changed since they were shown, and nothing was saved. Reload them and make the change again.')
      } else if (refused?.atAddedFolder) {
        setFieldError(refused.message)
        field.current?.focus()
      } else setSaveError(refused?.message ?? failureText(failure, 'The approved folders were not saved.'))
      return false
    } finally {
      if (!signal?.aborted) setSaving(false)
    }
  })

  async function add(event: FormEvent) {
    event.preventDefault()
    if (!state || saving) return
    const paths = state.folders.map(folder => folder.path)
    const check = paths.length >= state.maxFolders
      ? { ok: false as const, error: `${name} already has ${state.maxFolders} approved folders; remove one first.` }
      : checkApprovedFolder(state.os, state.home, draft, paths)
    if (!check.ok) { setFieldError(check.error); field.current?.focus(); return }
    setFieldError(null)
    if (await save(state, [...paths, check.path], `Added ${check.path}.`, check.path)) {
      setDraft('')
      // The new row pushes the field down, possibly out of sight.
      requestAnimationFrame(() => field.current?.scrollIntoView({ block: 'nearest' }))
    }
  }

  async function remove(path: string) {
    if (!state || saving) return
    // The button goes with its row: focus stays in the section.
    if (await save(state, state.folders.map(folder => folder.path).filter(item => item !== path), `Removed ${path}.`)) {
      // What the field said about the list as it was (the limit, a duplicate) no longer holds.
      setFieldError(null)
      field.current?.focus()
    }
  }

  const os = state?.os ?? null
  const helpId = `${id}-help`, errorId = `${id}-error`
  return <section aria-busy={saving} aria-labelledby="device-folders-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Deletes inside these folders run without asking." title="Approved folders" titleId="device-folders-title" />
    <p className="muted">Defaults: the <code>Harness</code> folder in the companion user’s home and the temp folders{state && state.defaults.length > 0
      ? <> ({state.defaults.map((path, index) => <span key={path}>{index > 0 && ', '}<code>{path}</code></span>)})</> : ''}.</p>
    <p className="muted">Deletes outside them ask you first, as do writes to system or protected files (shell profiles, SSH keys) and commands
      that could break the system. Unattended runs are refused instead. A guardrail against accidents, not a sandbox.</p>
    {loadError && <div className="error" role="alert"><span>{loadError}</span><button onClick={keepFocusInSection(load)} type="button">Retry</button></div>}
    {saveError && <p className="error" role="alert">{saveError}</p>}
    {notice && <p className="workspace-success" role="status">{notice}</p>}
    {state === null
      ? !loadError && <p className="muted" role="status">Loading approved folders…</p>
      : state.folders.length === 0
        ? <p className="muted">No approved folders: every delete on {name} asks first.</p>
        : <ul aria-label={`Approved folders on ${name}`} className="approved-folders">
          {state.folders.map(folder => <li key={folder.path}>
            <span><code>{folder.path}</code><small className="muted">{approvedFolderOriginLabels[folder.createdBy]}</small></span>
            <button aria-label={`Remove ${folder.path}`} className="secondary-button" disabled={saving}
              onClick={() => void remove(folder.path)} type="button">Remove</button>
          </li>)}
        </ul>}
    {state !== null && <form className="approved-folder-form" noValidate onSubmit={(event) => void add(event)}>
      <label htmlFor={`${id}-path`}>Add a folder</label>
      <div className="approved-folder-row">
        <input aria-describedby={fieldError ? `${errorId} ${helpId}` : helpId} aria-invalid={fieldError ? true : undefined} autoCapitalize="none"
          autoComplete="off" disabled={os === null} readOnly={saving} id={`${id}-path`} onChange={(event) => { setDraft(event.target.value); setFieldError(null) }}
          placeholder={os ? folderExample(os) : undefined} ref={field} spellCheck={false} value={draft} />
        <button disabled={saving || os === null} type="submit">{saving ? 'Saving…' : 'Add folder'}</button>
      </div>
      {fieldError && <span className="field-error" id={errorId}>{fieldError}</span>}
      <small id={helpId}>{os
        ? `A full path on this ${platformLabel(os)} device, such as ${folderExample(os)}.`
        : 'Available once the device has connected and reported its operating system.'}</small>
    </form>}
  </section>
}

function RootFingerprints({ support }: { support: DeviceSupport }) {
  if (support.roots.length === 0) return <p className="muted">The Harness root is not available yet.</p>
  return <ul className="devices-roots">
    {support.roots.map((root) => <li key={root.generation}>
      <span>Root{support.roots.length > 1 ? ` generation ${root.generation}` : ''} SHA-256 <code>{root.sha256}</code></span>
      <a className="button-link" download href={rootCertificatePath(root.generation)}>Download root certificate</a>
    </li>)}
  </ul>
}

function AddDevice({ support, list, listError, now, request, refresh, discardSetup, removing, openHttpsSettings }: {
  support: DeviceSupport | null
  list: DeviceSnapshot | null
  listError: string | null
  now: number
  request: typeof api
  refresh: () => number
  discardSetup: (setup: PendingSetup) => void
  removing: string | null
  openHttpsSettings: (() => void) | null
}) {
  const [targetChoice, setTargetChoice] = useState<string | null>(null)
  const [creating, setCreating] = useState<'installer' | 'registration' | null>(null)
  const [createError, setCreateError] = useState<string | null>(null)
  const [created, setCreated] = useState<(CreatedSetup & { generation: number }) | null>(null)
  const createdPanel = useRef<HTMLDivElement>(null)
  // It appears below the platform table, out of sight on a phone.
  useEffect(() => {
    if (created && document.activeElement === document.body) createdPanel.current?.focus()
  }, [created])
  if (!support) return <p className="muted" role="status">Loading device support…</p>
  const target = support.targets.find((item) => targetKey(item) === targetChoice) ?? support.targets[0] ?? null

  async function create(delivery: 'installer' | 'registration') {
    if (!target) return
    const restoreFocus = rememberFocus()
    setCreating(delivery)
    setCreateError(null)
    try {
      const value = await request<unknown>('/api/devices/enrollments', jsonRequest({ platform: target.platform, architecture: target.architecture, delivery }))
      const setup = decodeCreatedSetup(value)
      // A list read before this write cannot establish that a setup is gone.
      setCreated({ ...setup, generation: refresh() })
    } catch (failure) {
      setCreateError(failureText(failure, 'The setup could not be created.'))
      refresh()
      restoreFocus()
    } finally {
      setCreating(null)
    }
  }

  const canCreate = support.available && support.https && target !== null && creating === null
  const pending = list?.pending ?? []
  const verifying = created && (!list || list.generation < created.generation)
  const discard = (setup: PendingSetup) => <ConfirmButton key={setup.enrollmentId} className="danger-button" confirmLabel="Confirm discard"
    disabled={removing !== null} label={`Discard ${platformLabel(setup.platform, setup.architecture)} setup`}
    message="Discard this setup? Files already downloaded from it stop working." onConfirm={() => discardSetup(setup)}>Discard</ConfirmButton>
  const createdPending = created ? pending.find((row) => row.enrollmentId === created.enrollmentId) ?? null : null
  const otherPending = pending.filter((row) => row.enrollmentId !== created?.enrollmentId)
  return <>
    <section aria-labelledby="device-consequences-title" className={`${workspaceClasses.surface} devices-notice`}>
      <WorkspaceSurfaceHeader title="What adding a computer means" titleId="device-consequences-title" />
      <ul className="devices-consequences">
        <li><strong>Your Harness account can run commands on it,</strong> as the user who installs the companion. There is no per-agent or per-device permission, so anyone signed in as you has that power. Deletes outside its approved folders, writes to system files and commands that could break it ask you first; that is a guardrail against accidents, not a sandbox.</li>
        <li><strong>A command running on it can reach Harness.</strong> From that computer it can reach Harness over the LAN, and it runs with your account’s tools and your other devices. Treat a prompt injection on one device as reaching all of them.</li>
        <li><strong>Its screen contents leave it.</strong> Screenshots and recordings go to the conversation’s model provider, which can be a cloud service, and are stored on Harness.</li>
        <li><strong>It will trust the Harness root for every HTTPS site.</strong> Anyone able to read that root’s key could impersonate any site to this computer.</li>
        <li><strong>Keep it on your LAN.</strong> Do not publish the companion address or the web UI beyond the trusted network.</li>
      </ul>
    </section>

    {!support.available && <UnavailableNotice openHttpsSettings={openHttpsSettings} support={support} />}

    {support.available && !support.https && <section aria-labelledby="device-https-title" className={`${workspaceClasses.surface} devices-notice`}>
      <WorkspaceSurfaceHeader description="Setup material contains a secret, so it is generated and downloaded only over HTTPS." title="Open this page over HTTPS" titleId="device-https-title" />
      {support.httpsUrl
        ? <div className="form-actions"><a className="button-link" href={support.httpsUrl}>Open {support.httpsUrl}</a></div>
        : <p className="muted">No HTTPS address is configured yet.</p>}
      <p>If this browser does not trust Harness yet, install its root certificate first. Compare the fingerprint from a computer or phone that already trusts Harness.</p>
      <RootFingerprints support={support} />
    </section>}

    {support.payloadProblem && <p className="error" role="alert">{support.payloadProblem}</p>}
    {createError && <p className="error" role="alert">{createError}</p>}

    <section aria-labelledby="device-target-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader
        description={support.version ? `Companion ${support.version}${support.unsigned ? ' · unsigned package' : ''}` : undefined}
        title="Choose a platform"
        titleId="device-target-title"
      />
      {support.targets.length === 0
        ? <p className="muted">This Harness carries no companion packages.</p>
        : <table className="devices-table devices-targets">
          <caption className="visually-hidden">Supported platforms</caption>
          <thead><tr><th scope="col">Platform</th><th scope="col">Minimum OS</th><th scope="col">Desktops</th><th scope="col">Browsers</th><th scope="col">Download</th></tr></thead>
          <tbody>
            {support.targets.map((item) => {
              const key = targetKey(item)
              return <tr key={key}>
                <td data-label="Platform"><label className="devices-target-choice"><input checked={target !== null && targetKey(target) === key} name="device-target" disabled={creating !== null} onChange={() => setTargetChoice(key)} type="radio" /><span>{platformLabel(item.platform, item.architecture)}</span></label></td>
                <td data-label="Minimum OS">{item.osMinimum ?? 'Not stated'}</td>
                <td data-label="Desktops">{targetNames(item.desktopBackends)}</td>
                <td data-label="Browsers">{targetNames(item.browsers)}</td>
                <td data-label="Download">{targetSizeLabel(item)}</td>
              </tr>
            })}
          </tbody>
        </table>}
      <div className="form-actions">
        <button disabled={!canCreate} onClick={() => void create('installer')} type="button">{creating === 'installer' ? 'Generating…' : 'Generate installer'}</button>
        <button disabled={!canCreate} onClick={() => void create('registration')} type="button">{creating === 'registration' ? 'Generating…' : 'Already installed? Download registration file'}</button>
      </div>
      <p className="muted">A registration file is imported from the companion’s Settings, or by a generic installer. Both options create the same kind of setup, and nothing is registered until the file is used.</p>
      {support.https && target !== null && <p className="muted devices-generic-installer devices-digest">Generic installer for {platformLabel(target.platform)}: <a download={target.genericInstallerFileName} href={sessionResourceUrl(target.genericInstallerPath)}>{target.genericInstallerFileName}</a>. It holds no secret and asks for a registration file when run. SHA-256 <code>{target.sha256}</code>.</p>}
    </section>

    {created && <div ref={createdPanel} tabIndex={-1}>
      {verifying ? <p role="status">{listError ? 'Setup created. Retry the device list to check its status.' : 'Checking the new setup…'}</p>
        : createdPending ? <CreatedSetupPanel created={created} now={now} pending={createdPending} support={support} discard={discard(createdPending)} />
          : <p role="status">This setup is no longer waiting in the list. Check All devices for the registered computer.</p>}
    </div>}

    {support.available && support.https && !created && support.roots.length > 0 && <section aria-labelledby="device-root-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader description="Compare it from a computer or phone that already trusts Harness." title="Harness root" titleId="device-root-title" />
      <RootFingerprints support={support} />
    </section>}

    {otherPending.length > 0 && <section aria-labelledby="device-pending-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader description="Not registered devices. Each works until it is used or expires." title="Unused setups" titleId="device-pending-title" />
      <ul className="devices-pending">
        {otherPending.map((setup) => <li key={setup.enrollmentId}>
          <span>
            <strong>{platformLabel(setup.platform, setup.architecture)} · {setup.delivery === 'installer' ? 'installer' : 'registration file'}</strong>
            <small className="muted">{setupStateLabel(setup, now)} · expires {when(setup.expiresAt)}</small>
            {setup.setupSha256 && <small className="muted devices-digest">Last download SHA-256 <code>{setup.setupSha256}</code></small>}
          </span>
          <span className="devices-pending-actions">
            {support.https && setupIsUsable(setup, now) && <a className="button-link" download href={setupDownloadPath(setup)} title="A new download replaces the secret in the previous one, so its digest changes.">Download again</a>}
            {discard(setup)}
          </span>
        </li>)}
      </ul>
    </section>}
  </>
}

function ArchLinuxSteps() {
  return <details>
    <summary>On Arch Linux, do this first</summary>
    <p>Follow the steps for your desktop. Then sign out and in again before you run the installer.</p>
    {ARCH_DESKTOPS.map((desktop) => <Fragment key={desktop.name}>
      <h5>{desktop.name}</h5>
      <pre className="devices-commands"><code>{desktop.commands.join('\n')}</code></pre>
      {desktop.startup && <>
        <p>{desktop.name} does not start the companion when you sign in. Add this to <code>{desktop.startup.file}</code>:</p>
        <pre className="devices-commands"><code>{desktop.startup.lines.join('\n')}</code></pre>
        {desktop.startup.older && <>
          <p>If you have a <code>{desktop.startup.older.file}</code> instead, do not create that file: it would replace your settings. Add this to the one you have:</p>
          <pre className="devices-commands"><code>{desktop.startup.older.lines.join('\n')}</code></pre>
        </>}
      </>}
    </Fragment>)}
    <p>On Hyprland and Sway, agents can see the screen you share. They can use the mouse and keyboard only after someone at that computer turns on <strong>Direct control</strong> in the companion’s Settings.</p>
  </details>
}

function CreatedSetupPanel({ created, pending, now, support, discard }: {
  discard: React.ReactNode
  created: CreatedSetup
  pending: PendingSetup
  now: number
  support: DeviceSupport
}) {
  const fileName = pending.setupFileName ?? created.fileName
  const installer = created.delivery === 'installer'
  const usable = support.https && setupIsUsable(pending, now)
  return <section aria-labelledby="device-created-title" className={`${workspaceClasses.surface} devices-created`}>
    <WorkspaceSurfaceHeader
      description={`${platformLabel(created.platform, created.architecture)} · expires ${when(created.expiresAt)}`}
      title={usable ? installer ? 'Your installer is ready' : 'Your registration file is ready' : 'Setup status'}
      titleId="device-created-title"
    />
    <div className="form-actions">
      {usable
        ? <a className="button-link devices-download" download href={setupDownloadPath(pending)}>{pending.setupDownloadedAt ? 'Download again' : 'Download'}{fileName ? ` ${fileName}` : ''}</a>
        : <span className="status-chip unavailable">{support.https ? setupStateLabel(pending, now) : 'HTTPS required'}</span>}
      {discard}
    </div>
    {support.https && !usable && pending.state !== 'redeeming' && !pending.bound && <p className="muted">Generate a new one above.</p>}
    {pending.setupDownloadedAt && usable && <p className="muted">Each download carries a fresh secret and replaces the previous one, so only the newest file works, and its digest is the one below.</p>}
    {installer && <>
      {created.platform === 'linux' && <ArchLinuxSteps />}
      <h4>Run it</h4>
      {created.platform === 'windows'
        ? <p>{setupRunInstructions(created.platform, fileName).join(' ')}</p>
        : <pre className="devices-commands"><code>{setupRunInstructions(created.platform, fileName).join('\n')}</code></pre>}
      <p>It installs for that user, asks the operating system once for permission to add the Harness root, and then connects. The computer appears under All devices.</p>
      {created.platform === 'windows' && <p>This file is unsigned. Windows SmartScreen warns about it, and the elevation prompt shows an unknown publisher, on this first install only. Those warnings are accurate: nothing has verified who built this file, and clicking through them does not verify it. Where Smart App Control is on, Windows blocks the file outright. Antivirus software may also flag a program that captures the screen and sends input.</p>}
    </>}
    {!installer && <p>Import this file from the companion’s Settings, or give it to a generic installer. It carries the Harness addresses and a secret, so treat it like a password until it is used.</p>}
    <h4>Check what you downloaded</h4>
    <p>This download’s authenticity rests on your trusted LAN. It is not cryptographic proof: a machine able to intercept it could substitute the file. To reduce that risk, compare these from a computer or phone that already trusts Harness.</p>
    <dl className="https-certificate-details">
      <div><dt>{installer ? 'Installer' : 'File'} SHA-256</dt><dd>{pending.setupSha256 ? <code>{pending.setupSha256}</code> : 'Shown after the download starts.'}</dd></div>
    </dl>
    <RootFingerprints support={support} />
  </section>
}
