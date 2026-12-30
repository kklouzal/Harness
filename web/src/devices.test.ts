import assert from 'node:assert/strict'
import test from 'node:test'
import {
  ARCH_DESKTOPS,
  decodeCreatedSetup,
  decodeDeviceList,
  decodeDeviceSupport,
  deviceProblems,
  deviceStatus,
  lastSeenLabel,
  platformLabel,
  setupDownloadPath,
  setupIsUsable,
  setupRunInstructions,
  setupStateLabel,
  targetNames,
  updateLabel,
  type DeviceSupport,
} from './devices.ts'

const id = '10000000-0000-4000-8000-000000000001'
const enrollmentId = '10000000-0000-4000-8000-000000000002'
const now = Date.parse('2026-11-03T00:00:00Z')
const device = {
  id, state: 'active', name: 'dev-01', nodeLabel: 'dev-01', platform: 'linux', osVersion: 'Ubuntu 26.04', architecture: 'x86_64',
  version: '0.1.0+a', offeredVersion: '0.1.0+a', online: true, lastSeenAt: '2026-11-02T23:00:00Z', registeredAt: '2026-11-01T00:00:00Z', revokedAt: null,
  agentStopped: false, desktop: { ready: true, backend: 'x11', reason: null }, capabilities: ['exec'],
  certificate: { serial: 'abc', notAfter: '2027-02-01T00:00:00Z', generation: 1 },
  trust: { generation: 1, successorRootInstalled: null, successorCredentialInUse: null, error: null },
  serverCertificate: { serial: 'def', notAfter: '2028-01-01T00:00:00Z' }, companionUrlAcknowledged: 'https://c.example', companionUrlError: null,
  update: { state: 'idle', version: null, error: null },
}
const pending = { enrollmentId, deviceId: id, platform: 'windows', architecture: 'x86_64', delivery: 'installer', state: 'pending', createdAt: '2026-11-02T00:00:00Z',
  expiresAt: '2026-11-04T00:00:00Z', setupSha256: null, setupFileName: null, setupDownloadedAt: null, bound: false }
const support = { available: true, code: null, reason: null, https: true, httpsUrl: 'https://h.example/', companionUrl: 'https://c.example', payloadProblem: null,
  version: '0.1.0+a', unsigned: true, targets: [{ platform: 'linux', architecture: 'x86_64', format: 'executable', fileName: 'f', genericInstallerPath: '/api/devices/installers/linux/x86_64', genericInstallerFileName: 'g', size: 1024, sha256: 'aa',
    osMinimum: 'Ubuntu 26.04', desktopBackends: ['x11'], browsers: ['chrome'] }], roots: [{ generation: 1, sha256: 'bb' }] }
const decoded = (overrides: Record<string, unknown> = {}) => decodeDeviceList({ devices: [{ ...device, ...overrides }], pending: [] }).devices[0]!
const unavailable = (code: string): DeviceSupport => decodeDeviceSupport({ ...support, available: false, code, reason: 'why' })

test('the device list decodes the documented shape, with presence fields null while offline', () => {
  const list = decodeDeviceList({ devices: [device, { ...device, online: false, desktop: null, capabilities: null }], pending: [pending] })
  assert.deepEqual(list.devices[1]!.capabilities, [])
  assert.equal(list.devices[1]!.desktop, null)
  assert.equal(list.pending[0]!.enrollmentId, enrollmentId)
  for (const invalid of [null, {}, { devices: [], pending: null }, { devices: [{ ...device, id: 'x' }], pending: [] }, { devices: [{ ...device, online: 1 }], pending: [] },
    { devices: [{ ...device, lastSeenAt: 'never' }], pending: [] }, { devices: [{ ...device, capabilities: [1] }], pending: [] }, { devices: [], pending: [{ ...pending, delivery: 'other' }] }])
    assert.throws(() => decodeDeviceList(invalid), /invalid/)
})

test('support data must link only an HTTPS address', () => {
  assert.equal(decodeDeviceSupport(support).targets[0]!.size, 1024)
  assert.equal(decodeDeviceSupport({ ...support, httpsUrl: null }).httpsUrl, null)
  for (const invalid of [{ ...support, httpsUrl: 'http://h.example/' }, { ...support, httpsUrl: 'javascript:alert(1)' }, { ...support, available: 'yes' },
    { ...support, targets: [{}] }, { ...support, roots: [{ generation: 'one', sha256: 'x' }] }])
    assert.throws(() => decodeDeviceSupport(invalid), /invalid/)
})

test('a created setup keeps its identity, and a registration has no installer file name', () => {
  const created = { enrollmentId, deviceId: id, platform: 'linux', architecture: 'x86_64', delivery: 'registration', expiresAt: '2026-11-04T00:00:00Z', unsigned: true }
  assert.equal(decodeCreatedSetup(created).fileName, null)
  assert.throws(() => decodeCreatedSetup({ ...created, enrollmentId: '../x' }), /could not be read/)
})

test('download paths are built from the enrollment, by delivery', () => {
  assert.equal(setupDownloadPath({ enrollmentId, delivery: 'installer' }), `/api/devices/enrollments/${enrollmentId}/setup`)
  assert.equal(setupDownloadPath({ enrollmentId, delivery: 'registration' }), `/api/devices/enrollments/${enrollmentId}/registration`)
})

test('status: online, stopped, offline, and unreachable once no companion hostname exists', () => {
  assert.deepEqual(deviceStatus(decoded(), null), { label: 'Online', tone: 'reachable' })
  assert.equal(deviceStatus(decoded({ agentStopped: true }), null).label, 'Online · stopped by its user')
  assert.equal(deviceStatus(decoded({ online: false }), decodeDeviceSupport(support)).label, 'Offline')
  assert.equal(deviceStatus(decoded({ online: false }), unavailable('companion_hostname_missing')).label, 'Unreachable')
  assert.equal(deviceStatus(decoded({ online: false }), unavailable('hostname_missing')).label, 'Unreachable')
  assert.equal(deviceStatus(decoded({ online: false }), unavailable('kubernetes_required')).label, 'Offline')
})

test('last seen says Never connected rather than inventing a time', () => {
  assert.equal(lastSeenLabel(decoded({ online: false, lastSeenAt: null })), 'Never connected')
  assert.equal(lastSeenLabel(decoded()), 'Now')
})

test('the version column reports update state and failures', () => {
  assert.equal(updateLabel(decoded()), '0.1.0+a · up to date')
  assert.equal(updateLabel(decoded({ offeredVersion: '0.2.0+b' })), '0.1.0+a · update to 0.2.0+b offered')
  assert.equal(updateLabel(decoded({ update: { state: 'draining', version: '0.2.0+b', error: null } })), '0.1.0+a · draining 0.2.0+b')
  assert.equal(updateLabel(decoded({ update: { state: 'failed', version: null, error: 'bad slot' } })), '0.1.0+a · update failed')
  assert.equal(updateLabel(decoded({ version: null, offeredVersion: null })), 'Version not reported · up to date')
})

test('failures of renewal, update, trust and the companion address reach the page', () => {
  assert.deepEqual(deviceProblems(decoded(), now), [])
  assert.match(deviceProblems(decoded({ update: { state: 'failed', version: null, error: 'bad slot' } }), now)[0]!, /Update: bad slot/)
  assert.match(deviceProblems(decoded({ trust: { ...device.trust, error: 'no helper' } }), now)[0]!, /Trust: no helper/)
  assert.match(deviceProblems(decoded({ companionUrlError: 'no DNS' }), now)[0]!, /Companion hostname: no DNS/)
  assert.match(deviceProblems(decoded({ desktop: { ready: false, backend: null, reason: 'portal denied' } }), now)[0]!, /portal denied/)
  assert.match(deviceProblems(decoded({ certificate: { ...device.certificate, notAfter: '2026-11-01T00:00:00Z' } }), now)[0]!, /expired/)
  // Below the 30-day renewal point on a connected device, renewal is overdue; the same certificate offline is not a finding.
  const overdue = { certificate: { ...device.certificate, notAfter: '2026-11-20T00:00:00Z' } }
  assert.match(deviceProblems(decoded(overdue), now)[0]!, /has not renewed/)
  assert.deepEqual(deviceProblems(decoded({ ...overdue, online: false, desktop: null }), now), [])
})

test('a setup is downloadable only while unbound, pending and unexpired', () => {
  assert.equal(setupIsUsable(pending, now), true)
  assert.equal(setupIsUsable({ ...pending, bound: true }, now), false)
  assert.equal(setupIsUsable({ ...pending, state: 'expired' }, now), false)
  assert.equal(setupIsUsable({ ...pending, expiresAt: '2026-11-02T00:00:00Z' }, now), false)
  assert.equal(setupStateLabel(pending, now), 'Waiting for install')
  assert.equal(setupStateLabel({ ...pending, expiresAt: '2026-11-02T00:00:00Z' }, now), 'Expired')
  assert.equal(setupStateLabel({ ...pending, bound: true }, now), 'Registering')
})

test('run instructions give Linux’s exact command, and say not to run Windows elevated', () => {
  assert.deepEqual(setupRunInstructions('linux', 'setup-x'), ['chmod +x setup-x', './setup-x'])
  assert.match(setupRunInstructions('windows', 'setup.exe')[0]!, /not as an administrator/)
})

test('desktops and browsers are named in words, and an unknown one is shown as the manifest has it', () => {
  assert.equal(targetNames(['kde-plasma-wayland', 'hyprland', 'beos']), 'KDE Plasma on Wayland, Hyprland (Arch), beos')
  assert.equal(targetNames([]), 'Not stated')
})

test('Arch Linux steps name each desktop’s portal, and start the companion where the desktop does not', () => {
  const steps = Object.fromEntries(ARCH_DESKTOPS.map((desktop) => [desktop.name, desktop]))
  for (const [name, portal] of [['KDE Plasma', 'kde'], ['GNOME', 'gnome'], ['Hyprland', 'hyprland'], ['Sway', 'wlr']] as const)
    assert.match(steps[name]!.commands[0]!, new RegExp(`^sudo pacman -Syu --needed .* xdg-desktop-portal-${portal}\\b`))
  assert.equal(steps['GNOME']!.startup, null)
  assert.deepEqual(steps['Hyprland']!.startup!.older!.lines, ['exec-once = $HOME/.local/share/harness-companion/harness-companion launcher'])
  assert.deepEqual(steps['Hyprland']!.startup!.lines, ['hl.on("hyprland.start", function () hl.exec_cmd("$HOME/.local/share/harness-companion/harness-companion launcher") end)'])
  assert.equal(steps['Sway']!.startup!.lines.at(-1), 'exec ~/.local/share/harness-companion/harness-companion launcher')
})

test('platform labels are readable, and an unknown platform is shown as reported', () => {
  assert.equal(platformLabel('linux', 'x86_64'), 'Linux x64')
  assert.equal(platformLabel('windows'), 'Windows')
  assert.equal(platformLabel('plan9', 'mips'), 'plan9 mips')
  assert.equal(platformLabel(null), 'Not reported')
})

test('device usage decodes whole counts with named items, and summarizes what a removal leaves behind', async () => {
  const { decodeDeviceUsage, deviceUsageSummary, deviceUsageTotal } = await import('./devices.ts')
  const id = (n: number) => `00000000-0000-4000-8000-00000000000${n}`
  const usage = decodeDeviceUsage({
    conversations: { count: 3, items: [{ id: id(1), agentId: id(2), title: 'Backups' }] },
    bindings: { count: 1, items: [{ id: id(3), name: 'Ops channel' }] },
    cronJobs: { count: 0, items: [] },
  })
  assert.equal(deviceUsageTotal(usage), 4)
  assert.equal(deviceUsageSummary(usage), '3 conversations and 1 channel binding')
  const empty = decodeDeviceUsage({ conversations: { count: 0, items: [] }, bindings: { count: 0, items: [] }, cronJobs: { count: 0, items: [] } })
  assert.equal(deviceUsageSummary(empty), null)
  assert.equal(deviceUsageSummary({ ...empty, cronJobs: { count: 1, items: [] } }), '1 cron job')
  assert.equal(deviceUsageSummary({ conversations: { count: 2, items: [] }, bindings: { count: 2, items: [] }, cronJobs: { count: 5, items: [] } }),
    '2 conversations, 2 channel bindings and 5 cron jobs')
  // More names than the count, a missing section and a malformed item are refused, never shown partially.
  assert.throws(() => decodeDeviceUsage({ ...usage, bindings: { count: 0, items: [{ id: id(3), name: 'x' }] } }), /invalid/)
  assert.throws(() => decodeDeviceUsage({ conversations: usage.conversations, bindings: usage.bindings }), /invalid/)
  assert.throws(() => decodeDeviceUsage({ ...usage, conversations: { count: 1, items: [{ id: 'no', agentId: id(2), title: 'x' }] } }), /invalid/)
})
