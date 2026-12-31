// Registered companions and their setup material (docs/api.md#devices).
import { compactByteCount } from './byteCount.ts'
import { isRecord, isUuid } from './jsonValues.ts'
import { sessionResourceUrl } from './sessionTransport.ts'
import { formatDateTime } from './dateTime.ts'

export type CompanionDevice = {
  id: string
  state: 'active' | 'revoked'
  name: string | null
  nodeLabel: string
  platform: string | null
  osVersion: string | null
  architecture: string | null
  version: string | null
  offeredVersion: string | null
  online: boolean
  lastSeenAt: string | null
  registeredAt: string | null
  revokedAt: string | null
  agentStopped: boolean
  desktop: { ready: boolean; backend: string | null; reason: string | null } | null
  capabilities: string[]
  certificate: { serial: string | null; notAfter: string | null; generation: number | null }
  trust: { generation: number | null; successorRootInstalled: number | null; successorCredentialInUse: number | null; error: string | null }
  serverCertificate: { serial: string | null; notAfter: string | null }
  companionUrlAcknowledged: string | null
  companionUrlError: string | null
  update: { state: string | null; version: string | null; error: string | null }
}

export type PendingSetup = {
  enrollmentId: string
  deviceId: string
  platform: string
  architecture: string
  delivery: 'installer' | 'registration'
  state: string
  createdAt: string
  expiresAt: string
  setupSha256: string | null
  setupFileName: string | null
  setupDownloadedAt: string | null
  bound: boolean
}

export type DeviceList = { devices: CompanionDevice[]; pending: PendingSetup[] }

export type DeviceTarget = {
  platform: string
  architecture: string
  format: string
  fileName: string
  size: number
  sha256: string
  genericInstallerPath: string
  genericInstallerFileName: string
  osMinimum: string | null
  desktopBackends: string[]
  browsers: string[]
}

export type DeviceSupport = {
  available: boolean
  code: string | null
  reason: string | null
  https: boolean
  httpsUrl: string | null
  companionUrl: string | null
  payloadProblem: string | null
  version: string | null
  unsigned: boolean
  targets: DeviceTarget[]
  roots: Array<{ generation: number; sha256: string }>
}

export type CreatedSetup = {
  enrollmentId: string
  deviceId: string
  platform: string
  architecture: string
  delivery: 'installer' | 'registration'
  expiresAt: string
  fileName: string | null
}

const text = (value: unknown): value is string => typeof value === 'string'
const nullableText = (value: unknown): value is string | null => value === null || text(value)
const optionalText = (value: unknown): string | null => {
  if (value === undefined || value === null) return null
  if (!text(value)) throw new Error('Device data is invalid.')
  return value
}
const date = (value: unknown): value is string => text(value) && Number.isFinite(Date.parse(value))
const nullableDate = (value: unknown): value is string | null => value === null || date(value)
const nullableInteger = (value: unknown): value is number | null => value === null || Number.isSafeInteger(value)
const stringArray = (value: unknown): value is string[] => Array.isArray(value) && value.every(text)

function decodeDevice(value: unknown): CompanionDevice {
  if (!isRecord(value) || !isUuid(value.id) || value.state !== 'active' && value.state !== 'revoked'
      || !nullableText(value.name) || !text(value.nodeLabel) || value.nodeLabel.length === 0
      || !nullableText(value.platform) || !nullableText(value.osVersion) || !nullableText(value.architecture)
      || !nullableText(value.version) || !nullableText(value.offeredVersion)
      || typeof value.online !== 'boolean' || typeof value.agentStopped !== 'boolean'
      || !nullableDate(value.lastSeenAt) || !nullableDate(value.registeredAt) || !nullableDate(value.revokedAt)
      || !nullableText(value.companionUrlAcknowledged) || !nullableText(value.companionUrlError)
      || !isRecord(value.certificate) || !isRecord(value.trust) || !isRecord(value.serverCertificate) || !isRecord(value.update))
    throw new Error('Device data is invalid.')
  const { certificate, trust, serverCertificate, update } = value
  if (!nullableText(certificate.serial) || !nullableDate(certificate.notAfter) || !nullableInteger(certificate.generation)
      || !nullableInteger(trust.generation) || !nullableInteger(trust.successorRootInstalled)
      || !nullableInteger(trust.successorCredentialInUse) || !nullableText(trust.error)
      || !nullableText(serverCertificate.serial) || !nullableDate(serverCertificate.notAfter)
      || !nullableText(update.state) || !nullableText(update.version) || !nullableText(update.error))
    throw new Error('Device data is invalid.')
  // Both are null while the device is offline: presence alone reports them.
  const capabilities = value.capabilities ?? []
  if (!stringArray(capabilities)) throw new Error('Device data is invalid.')
  let desktop: CompanionDevice['desktop'] = null
  if (value.desktop !== null && value.desktop !== undefined) {
    if (!isRecord(value.desktop) || typeof value.desktop.ready !== 'boolean') throw new Error('Device data is invalid.')
    desktop = { ready: value.desktop.ready, backend: optionalText(value.desktop.backend), reason: optionalText(value.desktop.reason) }
  }
  return {
    id: value.id, state: value.state, name: value.name, nodeLabel: value.nodeLabel, platform: value.platform,
    osVersion: value.osVersion, architecture: value.architecture, version: value.version, offeredVersion: value.offeredVersion,
    online: value.online, lastSeenAt: value.lastSeenAt, registeredAt: value.registeredAt, revokedAt: value.revokedAt,
    agentStopped: value.agentStopped, desktop, capabilities,
    certificate: { serial: certificate.serial, notAfter: certificate.notAfter, generation: certificate.generation },
    trust: { generation: trust.generation, successorRootInstalled: trust.successorRootInstalled,
      successorCredentialInUse: trust.successorCredentialInUse, error: trust.error },
    serverCertificate: { serial: serverCertificate.serial, notAfter: serverCertificate.notAfter },
    companionUrlAcknowledged: value.companionUrlAcknowledged, companionUrlError: value.companionUrlError,
    update: { state: update.state, version: update.version, error: update.error },
  }
}

function decodePending(value: unknown): PendingSetup {
  if (!isRecord(value) || !isUuid(value.enrollmentId) || !isUuid(value.deviceId) || !text(value.platform) || !text(value.architecture)
      || value.delivery !== 'installer' && value.delivery !== 'registration' || !text(value.state)
      || !date(value.createdAt) || !date(value.expiresAt) || !nullableText(value.setupSha256) || !nullableText(value.setupFileName)
      || !nullableDate(value.setupDownloadedAt) || typeof value.bound !== 'boolean')
    throw new Error('Device setup data is invalid.')
  return {
    enrollmentId: value.enrollmentId, deviceId: value.deviceId, platform: value.platform, architecture: value.architecture,
    delivery: value.delivery, state: value.state, createdAt: value.createdAt, expiresAt: value.expiresAt,
    setupSha256: value.setupSha256, setupFileName: value.setupFileName, setupDownloadedAt: value.setupDownloadedAt, bound: value.bound,
  }
}

export function decodeDeviceList(value: unknown): DeviceList {
  if (!isRecord(value) || !Array.isArray(value.devices) || !Array.isArray(value.pending))
    throw new Error('The device list is invalid.')
  return { devices: value.devices.map(decodeDevice), pending: value.pending.map(decodePending) }
}

export function decodeDeviceSupport(value: unknown): DeviceSupport {
  if (!isRecord(value) || typeof value.available !== 'boolean' || !nullableText(value.code) || !nullableText(value.reason)
      || typeof value.https !== 'boolean' || !nullableText(value.httpsUrl) || !nullableText(value.companionUrl)
      || !nullableText(value.payloadProblem) || !nullableText(value.version) || typeof value.unsigned !== 'boolean'
      || !Array.isArray(value.targets) || !Array.isArray(value.roots)
      // The page links this address, and only an HTTPS one means what the page says it does.
      || typeof value.httpsUrl === 'string' && !value.httpsUrl.startsWith('https://'))
    throw new Error('Device support data is invalid.')
  const targets = value.targets.map((target): DeviceTarget => {
    if (!isRecord(target) || !text(target.platform) || !text(target.architecture) || !text(target.format) || !text(target.fileName)
        || !Number.isSafeInteger(target.size) || !text(target.sha256) || !nullableText(target.osMinimum ?? null)
        || !text(target.genericInstallerPath) || !target.genericInstallerPath.startsWith('/api/devices/installers/') || !text(target.genericInstallerFileName)
        || !stringArray(target.desktopBackends ?? []) || !stringArray(target.browsers ?? []))
      throw new Error('Device support data is invalid.')
    return { platform: target.platform, architecture: target.architecture, format: target.format, fileName: target.fileName,
      size: target.size as number, sha256: target.sha256, genericInstallerPath: target.genericInstallerPath, genericInstallerFileName: target.genericInstallerFileName,
      osMinimum: (target.osMinimum ?? null) as string | null,
      desktopBackends: (target.desktopBackends ?? []) as string[], browsers: (target.browsers ?? []) as string[] }
  })
  const roots = value.roots.map((root) => {
    if (!isRecord(root) || !Number.isSafeInteger(root.generation) || !text(root.sha256)) throw new Error('Device support data is invalid.')
    return { generation: root.generation as number, sha256: root.sha256 }
  })
  return { available: value.available, code: value.code, reason: value.reason, https: value.https, httpsUrl: value.httpsUrl,
    companionUrl: value.companionUrl, payloadProblem: value.payloadProblem, version: value.version, unsigned: value.unsigned, targets, roots }
}

export function decodeCreatedSetup(value: unknown): CreatedSetup {
  if (!isRecord(value) || !isUuid(value.enrollmentId) || !isUuid(value.deviceId) || !text(value.platform) || !text(value.architecture)
      || value.delivery !== 'installer' && value.delivery !== 'registration' || !date(value.expiresAt) || !nullableText(value.fileName ?? null))
    throw new Error('The new setup could not be read. Refresh the page before generating another.')
  return { enrollmentId: value.enrollmentId, deviceId: value.deviceId, platform: value.platform, architecture: value.architecture,
    delivery: value.delivery, expiresAt: value.expiresAt, fileName: (value.fileName ?? null) as string | null }
}

export const setupDownloadPath = (setup: Pick<PendingSetup, 'enrollmentId' | 'delivery'>): string =>
  sessionResourceUrl(`/api/devices/enrollments/${encodeURIComponent(setup.enrollmentId)}/${setup.delivery === 'installer' ? 'setup' : 'registration'}`)

const platformNames: Record<string, string> = { windows: 'Windows', linux: 'Linux', macos: 'macOS' }
const architectureNames: Record<string, string> = { x86_64: 'x64', x64: 'x64', aarch64: 'ARM64', arm64: 'ARM64' }

export function platformLabel(platform: string | null, architecture?: string | null): string {
  if (!platform) return 'Not reported'
  const name = platformNames[platform] ?? platform
  if (!architecture) return name
  return `${name} ${architectureNames[architecture] ?? architecture}`
}

export const targetKey = (target: Pick<DeviceTarget, 'platform' | 'architecture'>): string => `${target.platform}/${target.architecture}`

export function deviceDisplayName(device: CompanionDevice): string {
  return device.name ?? device.nodeLabel
}

export type DeviceStatusTone = 'reachable' | 'checking' | 'unavailable'

/** The hostname-less feature state matters only for the offline wording: without a companion
 * hostname, a device cannot reach Harness, whatever it was doing. */
export function deviceStatus(device: CompanionDevice, support: DeviceSupport | null): { label: string; tone: DeviceStatusTone } {
  if (device.online) {
    if (device.agentStopped) return { label: 'Online · stopped by its user', tone: 'checking' }
    return { label: 'Online', tone: 'reachable' }
  }
  if (support?.code === 'companion_hostname_missing' || support?.code === 'hostname_missing')
    return { label: 'Unreachable', tone: 'unavailable' }
  return { label: 'Offline', tone: 'unavailable' }
}

export function lastSeenLabel(device: CompanionDevice): string {
  if (device.online) return 'Now'
  return device.lastSeenAt ? formatDateTime(device.lastSeenAt) : 'Never connected'
}

export function updateLabel(device: CompanionDevice): string {
  const version = device.version ?? 'Version not reported'
  if (device.update.error) return `${version} · update failed`
  if (device.update.state && device.update.state !== 'idle' && device.update.state !== 'current')
    return `${version} · ${device.update.state.replaceAll('_', ' ')}${device.update.version ? ` ${device.update.version}` : ''}`
  if (device.offeredVersion && device.version && device.offeredVersion !== device.version)
    return `${version} · update to ${device.offeredVersion} offered`
  return `${version} · up to date`
}

// A companion renews at 30 days remaining; a day's slack covers a device that has only just connected.
const RENEWAL_OVERDUE_MS = 29 * 24 * 60 * 60 * 1000

/** Everything about this device a person should see without opening its details. */
export function deviceProblems(device: CompanionDevice, now: number): string[] {
  const problems: string[] = []
  if (device.update.error) problems.push(`Update: ${device.update.error}`)
  if (device.trust.error) problems.push(`Trust: ${device.trust.error}`)
  if (device.companionUrlError) problems.push(`Companion hostname: ${device.companionUrlError}`)
  if (device.desktop && !device.desktop.ready && device.desktop.reason) problems.push(`Desktop: ${device.desktop.reason}`)
  const notAfter = device.certificate.notAfter ? Date.parse(device.certificate.notAfter) : null
  if (notAfter !== null && notAfter <= now) problems.push(`Certificate expired ${formatDateTime(notAfter)}. It renews when the device next connects.`)
  else if (notAfter !== null && device.online && notAfter - now < RENEWAL_OVERDUE_MS)
    problems.push(`Certificate expires ${formatDateTime(notAfter)} and has not renewed.`)
  return problems
}

export function setupIsUsable(setup: Pick<PendingSetup, 'state' | 'expiresAt' | 'bound'>, now: number): boolean {
  return !setup.bound && setup.state === 'pending' && Date.parse(setup.expiresAt) > now
}

export function setupStateLabel(setup: Pick<PendingSetup, 'state' | 'expiresAt' | 'bound'>, now: number): string {
  if (setup.state === 'expired' || !setup.bound && Date.parse(setup.expiresAt) <= now) return 'Expired'
  if (setup.bound || setup.state === 'redeeming') return 'Registering'
  return 'Waiting for install'
}

// What the companion's manifest (scripts/build-companion-payload-manifest) calls desktops and browsers. A name says
// where that one was tested when that is not everywhere the companion runs (docs/companion.md#linux-desktops).
const TARGET_NAMES: Record<string, string> = {
  'kde-plasma-x11': 'KDE Plasma on X11 (Ubuntu)',
  'kde-plasma-wayland': 'KDE Plasma on Wayland',
  'gnome-wayland': 'GNOME (Arch)',
  hyprland: 'Hyprland (Arch)',
  sway: 'Sway (Arch)',
  'windows-interactive': 'Windows desktop',
  chrome: 'Chrome',
  chromium: 'Chromium (Arch)',
  edge: 'Edge',
}

export const targetNames = (names: string[]): string => names.map((name) => TARGET_NAMES[name] ?? name).join(', ') || 'Not stated'

/** What an Arch Linux desktop needs before the installer runs, and the lines that start the companion where the desktop does not. */
export const ARCH_DESKTOPS: Array<{ name: string; commands: string[]; startup: { file: string; lines: string[]; older?: { file: string; lines: string[] } } | null }> = (() => {
  const install = (...packages: string[]) => `sudo pacman -Syu --needed pipewire wireplumber polkit xdg-desktop-portal webkitgtk-6.0 ${packages.join(' ')}`
  const launcher = '.local/share/harness-companion/harness-companion launcher'
  return [
    { name: 'KDE Plasma', commands: [install('xdg-desktop-portal-kde')], startup: null },
    { name: 'GNOME', commands: [install('xdg-desktop-portal-gnome')], startup: null },
    {
      name: 'Hyprland',
      commands: [install('xdg-desktop-portal-hyprland', 'hyprpolkitagent'), 'systemctl --user enable --now hyprpolkitagent'],
      startup: { file: '~/.config/hypr/hyprland.lua', lines: [`hl.on("hyprland.start", function () hl.exec_cmd("$HOME/${launcher}") end)`],
        // Before 0.57. There a hyprland.lua, even one made for this line alone, replaces the whole hyprland.conf.
        older: { file: '~/.config/hypr/hyprland.conf', lines: [`exec-once = $HOME/${launcher}`] } },
    },
    {
      name: 'Sway',
      commands: [install('xdg-desktop-portal-wlr', 'slurp', 'polkit-kde-agent')],
      startup: { file: '~/.config/sway/config', lines: ['exec /usr/lib/polkit-kde-authentication-agent-1', `exec ~/${launcher}`] },
    },
  ]
})()

/** The exact way to start a downloaded setup file. */
export function setupRunInstructions(platform: string, fileName: string | null): string[] {
  if (platform === 'windows') return ['Run the downloaded file as your usual desktop user, not as an administrator.']
  const file = fileName ?? 'the downloaded file'
  return [`chmod +x ${file}`, `./${file}`]
}

export const targetSizeLabel = (target: DeviceTarget): string => compactByteCount(target.size)

/** What is set to run its tools on a device (GET /api/devices/{id}/usage): whole counts, and up to 20 of each by name. */
export type DeviceUsage = {
  conversations: { count: number; items: Array<{ id: string; agentId: string; title: string }> }
  bindings: { count: number; items: Array<{ id: string; name: string }> }
  cronJobs: { count: number; items: Array<{ id: string; conversationTitle: string; prompt: string }> }
}

export function decodeDeviceUsage(value: unknown): DeviceUsage {
  const invalid = (): never => { throw new Error('Device usage data is invalid.') }
  const section = <T>(part: unknown, item: (row: Record<string, unknown>) => T | null): { count: number; items: T[] } => {
    if (!isRecord(part) || !Number.isSafeInteger(part.count) || (part.count as number) < 0 || !Array.isArray(part.items)) return invalid()
    const items = part.items.map((row) => (isRecord(row) ? item(row) : null) ?? invalid())
    if (items.length > (part.count as number)) return invalid()
    return { count: part.count as number, items }
  }
  if (!isRecord(value)) return invalid()
  return {
    conversations: section(value.conversations, (row) => isUuid(row.id) && isUuid(row.agentId) && text(row.title) ? { id: row.id, agentId: row.agentId, title: row.title } : null),
    bindings: section(value.bindings, (row) => isUuid(row.id) && text(row.name) ? { id: row.id, name: row.name } : null),
    cronJobs: section(value.cronJobs, (row) => isUuid(row.id) && text(row.conversationTitle) && text(row.prompt)
      ? { id: row.id, conversationTitle: row.conversationTitle, prompt: row.prompt } : null),
  }
}

export const deviceUsageTotal = (usage: DeviceUsage): number => usage.conversations.count + usage.bindings.count + usage.cronJobs.count

/** One line for the removal confirmation: what will be left pointing at the device. Null when nothing is. */
export function deviceUsageSummary(usage: DeviceUsage): string | null {
  const parts = [
    [usage.conversations.count, 'conversation', 'conversations'],
    [usage.bindings.count, 'channel binding', 'channel bindings'],
    [usage.cronJobs.count, 'cron job', 'cron jobs'],
  ].filter(([count]) => (count as number) > 0).map(([count, one, many]) => `${count} ${count === 1 ? one : many}`)
  if (parts.length === 0) return null
  return parts.length === 1 ? parts[0]! : `${parts.slice(0, -1).join(', ')} and ${parts.at(-1)}`
}
