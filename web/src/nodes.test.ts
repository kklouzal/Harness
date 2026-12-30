import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeNodeAssignment,
  decodeNodeList,
  decodeNodeSelection,
  bindingNodeSummary,
  multiUserDeviceWarning,
  multiUserEveryDeviceWarning,
  nodeFieldHelp,
  nodeRestrictionHelp,
  nodeFieldOptions,
  nodeFieldValue,
  nodeIdFromField,
  nodeOptionLabel,
  nodeWriteField,
  projectDeviceHelp,
  savedNodeNote,
  selectedNodeNote,
  type NodeSummary,
} from './nodes.ts'

const conversationId = '10000000-0000-4000-8000-000000000001'
const deviceId = '10000000-0000-4000-8000-000000000002'
const harness = { id: null, kind: 'harness', label: 'Harness', state: 'active', online: true, agentStopped: false, updating: false, removed: false,
  lastSeenAt: null, platform: null, capabilities: [], desktop: null }
const device = { ...harness, id: deviceId, kind: 'device', label: 'dev-01', platform: 'linux', lastSeenAt: '2026-11-02T18:00:00Z' }
const summary = (overrides: Partial<NodeSummary> = {}): NodeSummary => ({ ...decodeNodeList({ nodes: [device] })[0]!, ...overrides })
const selection = { conversationId, source: 'web', editable: true, reason: null, hidden: false, scope: 'any_device', nodeId: deviceId, node: device, options: [harness, device] }

test('a node summary ties Harness to the null id, so a device can never read as Harness', () => {
  assert.deepEqual(decodeNodeList({ nodes: [harness, device], hasActiveDevice: true }).map((node) => node.label), ['Harness', 'dev-01'])
  for (const invalid of [null, {}, { nodes: [{ ...harness, id: deviceId }] }, { nodes: [{ ...device, id: null }] }, { nodes: [{ ...device, id: 'not-a-uuid' }] },
    { nodes: [{ ...device, online: 'true' }] }, { nodes: [{ ...device, lastSeenAt: 'yesterday' }] }, { nodes: [{ ...device, label: '' }] }, { nodes: [device, device] }])
    assert.throws(() => decodeNodeList(invalid), /invalid/)
})

test('a node selection must be this conversation’s, and its node must be the selected one', () => {
  assert.equal(decodeNodeSelection(selection, conversationId).node.label, 'dev-01')
  for (const invalid of [{ ...selection, conversationId: deviceId }, { ...selection, source: 'other' }, { ...selection, editable: 'yes' },
    { ...selection, scope: 'other' }, { ...selection, nodeId: null }, { ...selection, options: null }])
    assert.throws(() => decodeNodeSelection(invalid, conversationId), /invalid/)
})

test('option labels name each state, and removed and offline outrank the rest', () => {
  assert.equal(nodeOptionLabel(decodeNodeList({ nodes: [harness] })[0]!), 'Harness')
  assert.equal(nodeOptionLabel(summary({ online: true })), 'dev-01 (online)')
  assert.equal(nodeOptionLabel(summary({ online: false })), 'dev-01 (offline)')
  assert.equal(nodeOptionLabel(summary({ agentStopped: true })), 'dev-01 (stopped)')
  assert.equal(nodeOptionLabel(summary({ updating: true })), 'dev-01 (updating)')
  assert.equal(nodeOptionLabel(summary({ online: false, agentStopped: true })), 'dev-01 (offline)')
  assert.equal(nodeOptionLabel(summary({ state: 'revoked', removed: true, online: false })), 'dev-01 (removed)')
})

test('a selected node’s note says nothing falls back, and a healthy node has no note', () => {
  assert.equal(selectedNodeNote(summary()), null)
  assert.match(selectedNodeNote(summary({ online: false }))!, /offline.*nothing falls back to Harness/)
  assert.match(selectedNodeNote(summary({ removed: true, online: false }))!, /removed.*nothing runs anywhere else/)
  assert.match(selectedNodeNote(summary({ agentStopped: true }))!, /stopped the agent/)
})

test('Harness is the empty field value, in both directions', () => {
  assert.equal(nodeFieldValue(null), '')
  assert.equal(nodeIdFromField(''), null)
  assert.equal(nodeIdFromField(deviceId), deviceId)
})

test('form options keep a saved node selectable when the list failed or omits it', () => {
  assert.deepEqual(nodeFieldOptions(null, null, null), [{ value: '', label: 'Harness' }])
  assert.deepEqual(nodeFieldOptions(null, deviceId, null), [{ value: '', label: 'Harness' }, { value: deviceId, label: 'Saved device' }])
  assert.deepEqual(nodeFieldOptions(null, deviceId, summary({ removed: true, online: false })).at(-1), { value: deviceId, label: 'dev-01 (removed)' })
  const listed = decodeNodeList({ nodes: [harness, device] })
  assert.deepEqual(nodeFieldOptions(listed, deviceId, listed[1]!), [{ value: '', label: 'Harness' }, { value: deviceId, label: 'dev-01 (online)' }])
})

test('a write names the node only when it changed; moving back to Harness is an explicit null', () => {
  assert.deepEqual(nodeWriteField(null, null), {})
  assert.deepEqual(nodeWriteField(deviceId, deviceId), {})
  assert.deepEqual(nodeWriteField(deviceId, null), { nodeId: deviceId })
  assert.deepEqual(nodeWriteField(null, deviceId), { nodeId: null })
})

test('a binding or job with no node fields is on Harness; invalid ones are refused', () => {
  assert.deepEqual(decodeNodeAssignment({}), { nodeId: null, node: null })
  assert.equal(decodeNodeAssignment({ nodeId: deviceId, node: device }).node?.label, 'dev-01')
  assert.throws(() => decodeNodeAssignment({ nodeId: 'x' }), /invalid/)
  assert.throws(() => decodeNodeAssignment({ nodeId: null, node: device }), /invalid/)
})

test('the multi-user warning names the computer and who can act on it', () => {
  assert.match(multiUserDeviceWarning('dev-01'), /Everyone allowed on this binding can then run commands on dev-01/)
})

test('the help says whether a model can pick another node', () => {
  assert.match(nodeFieldHelp(true), /a model cannot pick another/)
  assert.match(nodeFieldHelp(false), /unless the agent names another/)
  assert.match(nodeRestrictionHelp(true), /Turn off to let the agent/)
  assert.match(nodeRestrictionHelp(false), /anyone who can talk to this binding can ask it to/)
  assert.match(multiUserEveryDeviceWarning, /run commands on every device/)
  assert.equal(bindingNodeSummary('Harness', true), 'Harness')
  assert.equal(bindingNodeSummary('Harness', false), 'Harness by default; any device can be used')
})

test('in a coding conversation the choice is a device beside the project, which stays on Harness', () => {
  const project = decodeNodeSelection({ ...selection, source: 'coding', scope: 'project' }, conversationId)
  assert.deepEqual(project.options.map((node) => nodeOptionLabel(node, true)), ['None', 'dev-01 (online)'])
  assert.deepEqual(nodeFieldOptions(null, null, null, true), [{ value: '', label: 'None' }])
  assert.match(projectDeviceHelp('dev-01', false), /files, commands and git stay on Harness\. The agent uses dev-01 for everything else: its screen, mouse and keyboard/)
  assert.match(projectDeviceHelp(null, false), /can still use one when you name it/)
  assert.match(projectDeviceHelp(null, true), /uses no device/)
  // Nothing of the project fails with its device, so the notes do not say that all tool calls do.
  assert.match(selectedNodeNote(summary({ online: false }), true)!, /offline.*work on the project goes on/)
  assert.match(selectedNodeNote(summary({ removed: true, online: false }), true)!, /The project itself is not affected/)
  assert.equal(bindingNodeSummary('Harness', true, true), 'Harness')
  assert.equal(bindingNodeSummary('Harness', false, true), 'Harness, with any device')
  assert.equal(bindingNodeSummary('dev-01 (online)', true, true, 'dev-01 (online)'), 'Harness, with dev-01 (online)')
  assert.equal(bindingNodeSummary('dev-01 (online)', false, true, 'dev-01 (online)'), 'Harness, with dev-01 (online) or any device')
  assert.match(nodeRestrictionHelp(true, true), /any of your devices/)
})

test('a saved choice says what it means, and when it counts while a turn runs', () => {
  const chat = decodeNodeSelection(selection, conversationId)
  const project = decodeNodeSelection({ ...selection, source: 'coding', scope: 'project' }, conversationId)
  assert.equal(savedNodeNote(chat, false), null)
  assert.match(savedNodeNote(chat, true)!, /^The turn in progress keeps what it started with; the change counts from the next one\.$/)
  assert.match(savedNodeNote(project, false)!, /The agent uses dev-01 for everything else.*testing there\.$/)
  assert.match(savedNodeNote(project, true)!, /testing there\. The turn in progress keeps/)
})
