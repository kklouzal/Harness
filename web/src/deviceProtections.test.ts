import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import {
  approvedFoldersBody,
  approvedFoldersFailure,
  approvedFoldersPath,
  checkApprovedFolder,
  readApprovedFolders,
  type DevicePathOs,
} from './approvedFolders.ts'
import {
  conversationGrantFolders,
  defaultFolderChoice,
  deviceConfirmationBody,
  deviceConfirmationHeadline,
  deviceConfirmationPath,
  deviceConfirmationScopes,
  isDeviceConfirmationList,
  readDeviceConfirmationAnswer,
  readDeviceConfirmations,
  type DeviceActionFinding,
} from './deviceProtections.ts'
import { isConversationState } from './appState.ts'
import { createMcpLiveStore } from './mcpLiveActivity.ts'
import { decodeAttentionPage } from './notifications.ts'

const id = (n: number) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const finding = (overrides: Partial<DeviceActionFinding> = {}): DeviceActionFinding => ({
  kind: 'delete_outside_folders', reason: 'It deletes files outside the approved folders.', targets: ['/home/me/a/b/c/file.txt'],
  folderChoices: ['/home/me/a', '/home/me/a/b', '/home/me/a/b/c'], ...overrides,
})
const card = (overrides: Record<string, unknown> = {}) => ({
  id: id(1), runId: id(2), toolExecutionId: id(3), toolName: 'exec', deviceId: id(4), node: 'dev-01',
  summary: 'rm /home/me/a/b/c/file.txt', findings: [finding()], onceOnly: false, decisions: ['once', 'conversation', 'folder', 'decline'],
  folderChoices: ['/home/me/a', '/home/me/a/b', '/home/me/a/b/c'], createdAt: '2026-11-07T10:00:00Z', expiresAt: '2026-11-07T10:10:00Z', subagent: null, ...overrides,
})
const onceOnlyCard = (kind: 'catastrophic' | 'protected_path') =>
  card({ findings: [finding({ kind, folderChoices: [] })], onceOnly: true, decisions: ['once', 'decline'], folderChoices: [] })

test('a delete outside the folders offers the server’s scopes, the depth choices shallowest to deepest, the deepest preselected', () => {
  const [decoded] = readDeviceConfirmations([card()])
  const scopes = deviceConfirmationScopes(decoded!)
  assert.deepEqual(scopes, { conversation: true, folderChoices: ['/home/me/a', '/home/me/a/b', '/home/me/a/b/c'] })
  assert.equal(defaultFolderChoice(scopes.folderChoices), '/home/me/a/b/c')
  assert.equal(defaultFolderChoice([]), null)
  // Whose call it is: the conversation's own agent's, unless a subagent is named.
  assert.equal(decoded!.subagent, null)
  assert.equal(readDeviceConfirmations([card({ subagent: 'Clean up' })])[0]!.subagent, 'Clean up')
  // Approve for this conversation grants each finding's deepest choice, and the card says which.
  assert.deepEqual(conversationGrantFolders(decoded!), ['/home/me/a/b/c'])
})

test('a catastrophic or protected-path card allows only Approve once and Deny', () => {
  for (const kind of ['catastrophic', 'protected_path'] as const)
    assert.deepEqual(deviceConfirmationScopes(readDeviceConfirmations([onceOnlyCard(kind)])[0]!), { conversation: false, folderChoices: [] })
})

test('a delete with no folder to add offers neither Add folder nor, when the server says so, this conversation', () => {
  const unresolved = card({ findings: [finding({ targets: ['$TARGET'], folderChoices: [] })], decisions: ['once', 'decline'], folderChoices: [] })
  assert.deepEqual(deviceConfirmationScopes(readDeviceConfirmations([unresolved])[0]!), { conversation: false, folderChoices: [] })
  const folderOnly = card({ decisions: ['once', 'folder', 'decline'] })
  assert.deepEqual(deviceConfirmationScopes(readDeviceConfirmations([folderOnly])[0]!).conversation, false)
})

test('a card’s decisions are once and decline in order, never a scope on a once-only card, and folder exactly with choices', () => {
  const refused = (overrides: Record<string, unknown>) => assert.throws(() => readDeviceConfirmations([card(overrides)]), /decisions/, JSON.stringify(overrides))
  refused({ decisions: ['conversation', 'once', 'decline'] })
  refused({ decisions: ['once', 'conversation', 'folder'] })
  refused({ decisions: ['once', 'once', 'decline'] })
  refused({ decisions: ['once', 'forever', 'decline'] })
  refused({ decisions: ['once', 'conversation', 'decline'] })
  refused({ folderChoices: [] })
  refused({ onceOnly: true })
  assert.throws(() => readDeviceConfirmations([card({ onceOnly: 'no' })]), /onceOnly/)
  assert.throws(() => readDeviceConfirmations([card({ subagent: '' })]), /subagent/)
})

test('the headline names the most serious kind', () => {
  assert.equal(deviceConfirmationHeadline({ findings: [finding()] }), 'delete_outside_folders')
  assert.equal(deviceConfirmationHeadline({ findings: [finding(), finding({ kind: 'protected_path', folderChoices: [] })] }), 'protected_path')
  assert.equal(deviceConfirmationHeadline({ findings: [finding({ kind: 'protected_path', folderChoices: [] }), finding({ kind: 'catastrophic', folderChoices: [] })] }), 'catastrophic')
})

test('answers post the decision, and a folder only with the folder decision', () => {
  assert.equal(deviceConfirmationPath(id(9), id(1)), `/api/conversations/${id(9)}/device-confirmations/${id(1)}`)
  assert.deepEqual(deviceConfirmationBody('once', '/home/me/a'), { decision: 'once' })
  assert.deepEqual(deviceConfirmationBody('conversation', '/home/me/a'), { decision: 'conversation' })
  assert.deepEqual(deviceConfirmationBody('decline', '/home/me/a'), { decision: 'decline' })
  assert.deepEqual(deviceConfirmationBody('folder', '/home/me/a/b'), { decision: 'folder', folder: '/home/me/a/b' })
  assert.equal(readDeviceConfirmationAnswer({ id: id(1), status: 'approved_folder' }, id(1), 'folder'), 'approved_folder')
  assert.equal(readDeviceConfirmationAnswer({ id: id(1), status: 'declined' }, id(1), 'decline'), 'declined')
  assert.throws(() => readDeviceConfirmationAnswer({ id: id(1), status: 'approved_once' }, id(1), 'conversation'), /status/)
  assert.throws(() => readDeviceConfirmationAnswer({ id: id(2), status: 'approved_once' }, id(1), 'once'), /id/)
})

test('the snapshot section decodes 1–8 distinct cards and refuses anything else by field', () => {
  assert.equal(readDeviceConfirmations([card()])[0]!.node, 'dev-01')
  assert.equal(isDeviceConfirmationList([card(), card({ id: id(5) })]), true)
  assert.equal(isDeviceConfirmationList([]), false, 'the section is omitted when none is pending')
  assert.equal(isDeviceConfirmationList(Array.from({ length: 9 }, (_, n) => card({ id: id(100 + n) }))), false)
  assert.throws(() => readDeviceConfirmations([card(), card()]), /duplicate id/)
  assert.throws(() => readDeviceConfirmations([card({ findings: [] })]), /findings/)
  assert.throws(() => readDeviceConfirmations([card({ findings: [{ ...finding(), kind: 'network' }] })]), /findings\[0\]\.kind/)
  assert.throws(() => readDeviceConfirmations([card({ findings: [{ ...finding(), kind: 'catastrophic' }] })]), /folderChoices/,
    'only a delete outside the folders offers folders')
  assert.throws(() => readDeviceConfirmations([card({ findings: [{ ...finding(), targets: ['a', 'b', 'c', 'd', 'e'] }] })]), /targets/)
  assert.throws(() => readDeviceConfirmations([card({ node: '' })]), /node/)
  assert.throws(() => readDeviceConfirmations([card({ expiresAt: 'soon' })]), /expiresAt/)
})

test('conversation snapshots accept an optional valid deviceConfirmations section only', () => {
  const state = { conversationId: id(9), agentId: 'agent-a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null }
  assert.equal(isConversationState(state, id(9)), true)
  assert.equal(isConversationState({ ...state, deviceConfirmations: [card()] }, id(9)), true)
  assert.equal(isConversationState({ ...state, deviceConfirmations: [card({ summary: '' })] }, id(9)), false)
  assert.equal(isConversationState({ ...state, deviceConfirmations: [] }, id(9)), false)
  assert.equal(isConversationState({ ...state, deviceConfirmations: null }, id(9)), false)
})

test('device cards sit beside their shown tool call in the live store, apart from MCP requests', () => {
  const store = createMcpLiveStore((() => { throw new Error('no request') }) as never)
  let notified = 0
  store.subscribe(() => { notified++ })
  const [beside, alone] = readDeviceConfirmations([card(), card({ id: id(5), toolExecutionId: id(99) })])
  store.setDeviceConfirmations(id(9), [beside!, alone!], new Set([id(3)]))
  assert.equal(notified, 1)
  assert.equal(store.answers.read('device', id(1))?.conversationId, id(9))
  assert.deepEqual(store.deviceConfirmations(id(3)).map(item => item.id), [id(1)])
  assert.deepEqual(store.unhostedDeviceConfirmations().map(item => item.id), [id(5)])
  assert.deepEqual(store.elicitations(id(3)), [])
  const group = store.deviceConfirmations(id(3))
  store.setDeviceConfirmations(id(9), readDeviceConfirmations([card(), card({ id: id(5), toolExecutionId: id(99) })]), new Set([id(3)]))
  assert.equal(notified, 1, 'an equal snapshot changes nothing')
  assert.equal(store.deviceConfirmations(id(3)), group)
  store.setDeviceConfirmations(id(9), [], new Set([id(3)]))
  assert.deepEqual(store.deviceConfirmations(id(3)), [])
  assert.deepEqual(store.unhostedDeviceConfirmations(), [])
  assert.equal(store.answers.read('device', id(1)), null)
  assert.equal(notified, 2)
})

test('approved folders decode the device’s list with its OS, home and defaults', () => {
  assert.equal(approvedFoldersPath(id(4)), `/api/devices/${id(4)}/approved-folders`)
  const body = { deviceId: id(4), os: 'linux', home: '/home/me', defaults: ['/home/me/Harness', '/tmp'], maxFolders: 64, revision: 3,
    folders: [{ path: '/home/me/Harness', createdBy: 'default', createdAt: '2026-11-07T10:00:00Z' }] }
  assert.deepEqual(readApprovedFolders(body, id(4)), { os: 'linux', home: '/home/me', defaults: ['/home/me/Harness', '/tmp'], maxFolders: 64,
    revision: 3, folders: [{ path: '/home/me/Harness', createdBy: 'default', createdAt: '2026-11-07T10:00:00Z' }] })
  assert.equal(readApprovedFolders({ ...body, revision: 0 }, id(4)).revision, 0, 'a list never written')
  for (const revision of [undefined, -1, 1.5, '3', 2 ** 53])
    assert.throws(() => readApprovedFolders({ ...body, revision }, id(4)), /could not be read/, `revision ${String(revision)}`)
  assert.equal(readApprovedFolders({ ...body, os: null, home: null, defaults: [] }, id(4)).os, null)
  // The server's path semantics: Windows in any case, every other OS POSIX.
  assert.equal(readApprovedFolders({ ...body, os: 'Windows' }, id(4)).os, 'windows')
  assert.equal(readApprovedFolders({ ...body, os: 'macos' }, id(4)).os, 'macos')
  assert.equal(readApprovedFolders({ ...body, os: 'freebsd' }, id(4)).os, 'linux')
  assert.throws(() => readApprovedFolders(body, id(5)), /could not be read/, 'another device’s list')
  assert.throws(() => readApprovedFolders({ ...body, maxFolders: 0 }, id(4)))
  assert.throws(() => readApprovedFolders({ ...body, maxFolders: undefined }, id(4)))
  assert.throws(() => readApprovedFolders({ ...body, folders: [{ path: '/x', createdBy: 'admin', createdAt: '2026-11-07T10:00:00Z' }] }, id(4)))
  assert.throws(() => readApprovedFolders({ ...body, defaults: undefined }, id(4)))
})

test('a folder save names the revision it was read at; a conflict reloads and a refused folder is named', () => {
  assert.deepEqual(approvedFoldersBody({ revision: 7 }, ['/home/me/a']), { expectedRevision: 7, folders: ['/home/me/a'] })
  const sent = ['/home/me/Harness', '/etc/x', '/home/me/new']
  assert.deepEqual(approvedFoldersFailure(409, 'revision_conflict', { error: 'Changed.', code: 'revision_conflict' }, sent, null), { stale: true })
  assert.deepEqual(approvedFoldersFailure(400, null, { error: 'This folder cannot be approved.', field: 'folders[2]' }, sent, '/home/me/new'),
    { stale: false, message: 'This folder cannot be approved.', atAddedFolder: true })
  assert.deepEqual(approvedFoldersFailure(400, null, { error: 'This folder cannot be approved.', field: 'folders[1]' }, sent, '/home/me/new'),
    { stale: false, message: '/etc/x: This folder cannot be approved.', atAddedFolder: false }, 'a listed folder the server now refuses')
  assert.deepEqual(approvedFoldersFailure(400, null, { error: 'At most 64.', field: 'folders' }, sent, null),
    { stale: false, message: 'At most 64.', atAddedFolder: false })
  assert.equal(approvedFoldersFailure(409, 'device_os_unknown', { error: 'Connect it once.', code: 'device_os_unknown' }, sent, null), null)
  assert.equal(approvedFoldersFailure(500, null, null, sent, null), null)
})

// The shapes the server sends, as RunWorkerPostgreSqlTests.TheWireShapesAreTheFixtureTheWebDecodes checks them against the real
// code: the decoders read every field and know no other, so a field the server renames, adds or drops fails one side.
const wire = JSON.parse(readFileSync(new URL('../../tests/fixtures/device-protections-wire.json', import.meta.url), 'utf8')) as
  Record<'pendingCard' | 'approvedFolders' | 'attentionDeviceConfirmations', Record<string, unknown>>

test('the server’s pending card decodes field for field', () => {
  const [decoded] = readDeviceConfirmations([wire.pendingCard])
  assert.deepEqual(decoded, wire.pendingCard)
  assert.equal(isConversationState({ conversationId: id(5), agentId: id(6), messages: [], reasoningMessages: [], runs: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null, deviceConfirmations: [wire.pendingCard] }, id(5)), true)
})

test('the server’s approved-folders view decodes field for field', () => {
  const view = wire.approvedFolders
  assert.deepEqual(Object.keys(view).sort(), ['defaults', 'deviceId', 'folders', 'home', 'maxFolders', 'os', 'revision'])
  const decoded = readApprovedFolders(view, view.deviceId as string)
  assert.deepEqual(decoded, Object.fromEntries(Object.entries(view).filter(([key]) => key !== 'deviceId')))
  assert.deepEqual(approvedFoldersBody(decoded, decoded.folders.map(folder => folder.path)),
    { expectedRevision: view.revision, folders: (view.folders as { path: string }[]).map(folder => folder.path) })
})

test('the server’s attention device confirmations decode field for field', () => {
  const page = { protocol: 'attention-pages-v1', totalCount: 0, pendingQuestions: [], previousCursor: null, nextCursor: null, pendingConversationIds: [],
    selected: null, deviceConfirmations: wire.attentionDeviceConfirmations,
    memoryRequests: { totalCount: 0, requests: [] } }
  assert.deepEqual(decodeAttentionPage(page, { cursor: null, conversationId: null })?.deviceConfirmations, wire.attentionDeviceConfirmations)
})

const ok = (os: DevicePathOs, input: string, existing: string[] = [], home: string | null = null) => {
  const result = checkApprovedFolder(os, home, input, existing)
  assert.ok(result.ok, `${os} ${input}: ${result.ok ? '' : result.error}`)
  return result.path
}
const refused = (os: DevicePathOs | null, input: string, message: RegExp, existing: string[] = [], home: string | null = null) => {
  const result = checkApprovedFolder(os, home, input, existing)
  assert.equal(result.ok, false, `${os} ${input} is refused`)
  if (!result.ok) assert.match(result.error, message, `${os} ${input}`)
}

test('Windows folders: drive or UNC paths in either separator, stored with backslashes', () => {
  assert.equal(ok('windows', 'd:/Projects/web/'), 'd:\\Projects\\web')
  assert.equal(ok('windows', '  C:\\Users\\me\\Work\\\\Repos  '), 'C:\\Users\\me\\Work\\Repos')
  assert.equal(ok('windows', '\\\\nas\\share\\builds'), '\\\\nas\\share\\builds')
  assert.equal(ok('windows', '//nas/share/builds'), '\\\\nas\\share\\builds')
  assert.equal(ok('windows', 'C:\\Users\\me\\Harness2', ['C:\\Users\\me\\Harness']), 'C:\\Users\\me\\Harness2')
  assert.equal(ok('windows', 'C:\\Windows\\Temp\\build'), 'C:\\Windows\\Temp\\build', 'the server decides what a confirmation may offer')
  refused('windows', 'Projects\\web', /absolute path, such as D:\\Projects/)
  refused('windows', '/home/me', /absolute path/)
  refused('windows', 'C:Projects', /absolute path/)
  refused('windows', '~\\Projects', /absolute path/)
  refused('windows', 'D:\\', /whole drive/)
  refused('windows', 'D:', /absolute path/)
  refused('windows', '\\\\nas\\share\\', /whole drive or network share/)
  refused('windows', 'C:\\a\\..\\Windows', /without \. or \.\. parts/)
  refused('windows', 'c:/users/ME', /home folder itself/, [], 'C:\\Users\\me')
  refused('windows', 'c:\\USERS\\me\\harness\\', /already approved/, ['C:\\Users\\me\\Harness'])
})

test('POSIX folders: absolute and compared exactly, never the root or the home folder itself', () => {
  assert.equal(ok('linux', '/home/me//projects/'), '/home/me/projects')
  assert.equal(ok('linux', '/home/me/Harness', ['/home/me/harness']), '/home/me/Harness', 'POSIX compares exactly')
  assert.equal(ok('linux', '/home/me/projects', [], '/home/me'), '/home/me/projects')
  assert.equal(ok('macos', '/Users/me/Projects'), '/Users/me/Projects')
  refused('linux', 'home/me', /absolute path, such as \/home\/you\/projects/)
  refused('macos', '~/Projects', /absolute path, such as \/Users\/you\/Projects/)
  refused('linux', 'C:\\Users\\me', /absolute path/)
  refused('linux', '/', /root folder/)
  refused('linux', '//', /root folder/)
  refused('linux', '/home/me/', /home folder itself/, [], '/home/me')
  refused('linux', '/home/me/../../etc', /without \. or \.\. parts/)
  refused('linux', '/home/me/./x', /without \. or \.\. parts/)
  refused('linux', '/home/me/projects', /already approved/, ['/home/me/projects'])
})

test('every OS refuses empty, control characters, over-long paths and an unreported OS', () => {
  for (const os of ['windows', 'linux', 'macos'] as const) {
    refused(os, '   ', /Enter a folder path/)
    refused(os, os === 'windows' ? 'C:\\a\u0000b' : '/a\nb', /control character/)
    refused(os, os === 'windows' ? 'C:\\a\u0085b' : '/a\u0085b', /control character/)
    refused(os, (os === 'windows' ? 'C:\\' : '/') + 'a'.repeat(1_100), /at most 1,024/)
  }
  refused(null, '/home/me/x', /not reported its operating system/)
})
