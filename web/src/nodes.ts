// Where tools run: Harness or one enrolled device (docs/api.md#nodes). `id: null` always means Harness.
import { isRecord, isUuid } from './jsonValues.ts'
import { formatDateTime } from './dateTime.ts'

export type NodeSummary = {
  id: string | null
  kind: 'harness' | 'device'
  label: string
  state: 'active' | 'revoked'
  online: boolean
  agentStopped: boolean
  updating: boolean
  removed: boolean
  lastSeenAt: string | null
}

export type NodeSelection = {
  conversationId: string
  source: 'web' | 'coding' | 'binding' | 'cron' | 'subagent'
  editable: boolean
  reason: string | null
  hidden: boolean
  /** What the choice means for a call that names no node (docs/api.md#nodes). */
  scope: 'any_device' | 'fixed' | 'project' | 'project_fixed'
  nodeId: string | null
  node: NodeSummary
  options: NodeSummary[]
}

/** A coding conversation: the project stays on Harness, and the choice is the device used beside it. */
export const inProject = (selection: Pick<NodeSelection, 'scope'>): boolean =>
  selection.scope === 'project' || selection.scope === 'project_fixed'

/** A binding's or cron job's fixed node, as their routes report it. */
export type NodeAssignment = { nodeId: string | null; node: NodeSummary | null }

const invalid = (what: string): never => { throw new Error(`${what} is invalid.`) }

const nullableDate = (value: unknown): boolean =>
  value === null || typeof value === 'string' && Number.isFinite(Date.parse(value))

function decodeNodeSummary(value: unknown): NodeSummary {
  if (!isRecord(value)
      || !(value.id === null || isUuid(value.id))
      || value.kind !== 'harness' && value.kind !== 'device'
      || (value.kind === 'harness') !== (value.id === null)
      || typeof value.label !== 'string' || value.label.length === 0
      || value.state !== 'active' && value.state !== 'revoked'
      || typeof value.online !== 'boolean' || typeof value.agentStopped !== 'boolean'
      || typeof value.updating !== 'boolean' || typeof value.removed !== 'boolean'
      || !nullableDate(value.lastSeenAt))
    return invalid('Node data')
  return {
    id: value.id as string | null, kind: value.kind, label: value.label, state: value.state, online: value.online,
    agentStopped: value.agentStopped, updating: value.updating, removed: value.removed,
    lastSeenAt: value.lastSeenAt as string | null,
  }
}

export function decodeNodeList(value: unknown): NodeSummary[] {
  if (!isRecord(value) || !Array.isArray(value.nodes)) return invalid('The node list')
  const nodes = value.nodes.map(decodeNodeSummary)
  if (new Set(nodes.map((node) => node.id)).size !== nodes.length) return invalid('The node list')
  return nodes
}

export function decodeNodeSelection(value: unknown, conversationId: string): NodeSelection {
  if (!isRecord(value) || value.conversationId !== conversationId
      || !['web', 'coding', 'binding', 'cron', 'subagent'].includes(value.source as string)
      || typeof value.editable !== 'boolean' || typeof value.hidden !== 'boolean'
      || !(value.reason === null || typeof value.reason === 'string')
      || !['any_device', 'fixed', 'project', 'project_fixed'].includes(value.scope as string)
      || !(value.nodeId === null || isUuid(value.nodeId))
      || !Array.isArray(value.options))
    return invalid('The node selection')
  const node = decodeNodeSummary(value.node)
  if (node.id !== value.nodeId) return invalid('The node selection')
  return {
    conversationId, source: value.source as NodeSelection['source'], editable: value.editable, reason: value.reason,
    hidden: value.hidden, scope: value.scope as NodeSelection['scope'], nodeId: value.nodeId, node, options: value.options.map(decodeNodeSummary),
  }
}

/** The node fields on a binding or cron job. A row without them is on Harness: that is what the
 * routes mean by an unset node, and writes omit an unchanged node, so this never rewrites one. */
export function decodeNodeAssignment(item: Record<string, unknown>): NodeAssignment {
  const nodeId = item.nodeId ?? null
  if (nodeId !== null && !isUuid(nodeId)) return invalid('The node selection')
  const node = item.node === undefined || item.node === null ? null : decodeNodeSummary(item.node)
  if (node && node.id !== nodeId) return invalid('The node selection')
  return { nodeId, node }
}

/** A `<select>` holds Harness as the empty value. */
export const nodeFieldValue = (nodeId: string | null): string => nodeId ?? ''
export const nodeIdFromField = (value: string): string | null => value || null

function nodeStateLabel(node: NodeSummary): string | null {
  if (node.kind === 'harness') return null
  if (node.removed) return 'removed'
  if (!node.online) return 'offline'
  if (node.agentStopped) return 'stopped'
  if (node.updating) return 'updating'
  return 'online'
}

/** `project`: in a coding conversation Harness is no choice of its own, but the absence of a device. */
export function nodeOptionLabel(node: NodeSummary, project = false): string {
  if (project && node.kind === 'harness') return 'None'
  const state = nodeStateLabel(node)
  return state ? `${node.label} (${state})` : node.label
}

/** What a selected node's state means for the next tool call. Nothing ever falls back to another node. */
export function selectedNodeNote(node: NodeSummary, project = false): string | null {
  switch (nodeStateLabel(node)) {
    case 'removed':
      if (project) return `${node.label} was removed, so the agent cannot use it. The project itself is not affected. Choose another device, or None.`
      return `${node.label} was removed. Its tool calls fail, and nothing runs anywhere else, until another node is chosen in this field.`
    case 'offline':
      if (project) return `${node.label} is offline${node.lastSeenAt ? `, last seen ${formatDateTime(node.lastSeenAt)}` : ''}. The agent cannot use it until it returns; work on the project goes on.`
      return `${node.label} is offline${node.lastSeenAt ? `, last seen ${formatDateTime(node.lastSeenAt)}` : ''}. Tool calls fail until it returns; nothing falls back to Harness.`
    case 'stopped':
      return `A person stopped the agent on ${node.label}. Tool calls are refused until they choose Resume Agent.`
    case 'updating':
      return `${node.label} is updating. Tool calls may be refused until the update finishes.`
    default:
      return null
  }
}

/** Options for a binding or cron form. A saved node the list cannot show (the list failed, or has
 * not loaded yet) stays selectable, so an unrelated save never appears to move the binding. */
export function nodeFieldOptions(
  loaded: readonly NodeSummary[] | null,
  selectedId: string | null,
  selected: NodeSummary | null,
  project = false,
): Array<{ value: string; label: string }> {
  const options = (loaded ?? []).map((node) => ({ value: nodeFieldValue(node.id), label: nodeOptionLabel(node, project) }))
  if (!options.some((option) => option.value === '')) options.unshift({ value: '', label: project ? 'None' : 'Harness' })
  if (selectedId !== null && !options.some((option) => option.value === selectedId))
    options.push({ value: selectedId, label: selected ? nodeOptionLabel(selected) : 'Saved device' })
  return options
}

/** The body field for a write: omitted when unchanged (PUT preserves it, POST means Harness). */
export function nodeWriteField(draft: string | null, saved: string | null): { nodeId?: string | null } {
  return draft === saved ? {} : { nodeId: draft }
}

export const multiUserDeviceWarning = (label: string): string =>
  `Everyone allowed on this binding can then run commands on ${label}, as the user who installed its companion.`

export const multiUserEveryDeviceWarning =
  'Everyone allowed on this binding can then run commands on every device, as the user who installed each companion.'

/** A saved binding's Tools run on line: an unrestricted one must not read as if it stayed on that node. A coding binding's
 * project stays on Harness, so its line says which device is used beside it (`device`: null for none). */
export const bindingNodeSummary = (label: string, restricted: boolean, project = false, device: string | null = null): string =>
  project ? `Harness${device ? `, with ${device}` : ''}${restricted ? '' : `${device ? ' or' : ', with'} any device`}`
    : restricted ? label : `${label} by default; any device can be used`

const NODE_CHANGE_NOTE = 'Changing it applies from the next run and starts one new model continuation.'

/** The help under Tools run on. Cron forms and restricted bindings hold tools to the node; an unrestricted binding only defaults to it. */
export const nodeFieldHelp = (restricted: boolean): string => restricted
  ? `Commands and file tools always run on this node, and a model cannot pick another. ${NODE_CHANGE_NOTE}`
  : `Commands and file tools run on this node unless the agent names another. ${NODE_CHANGE_NOTE}`

export const nodeRestrictionHelp = (restricted: boolean, project = false): string => project
  ? restricted ? 'Turn off to let the agent use any of your devices when a conversation calls for it.'
    : 'The agent can use any of your devices, and anyone who can talk to this binding can ask it to.'
  : restricted
    ? 'Turn off to let the agent send tools to Harness or any device when a conversation calls for it.'
    : 'The agent can send tools to Harness or any device, and anyone who can talk to this binding can ask it to.'

const PROJECT_STAYS = 'The project’s files, commands and git stay on Harness.'

/** What the Device choice of a coding conversation or coding binding means. */
export const projectDeviceHelp = (device: string | null, restricted: boolean): string => device === null
  ? `${PROJECT_STAYS} ${restricted ? 'The agent uses no device.' : 'No device is chosen; the agent can still use one when you name it.'}`
  : `${PROJECT_STAYS} The agent uses ${device} for everything else: its screen, mouse and keyboard, the files on it, and running or testing there.`

/** Shown once a choice is saved: what it means, and from when. Null when there is nothing to add to the field itself. */
export function savedNodeNote(selection: NodeSelection, working: boolean): string | null {
  const project = inProject(selection)
  const device = selection.node.kind === 'device' ? selection.node.label : null
  const meaning = project ? projectDeviceHelp(device, selection.scope === 'project_fixed') : null
  const when = working ? `The turn in progress keeps what it started with; the change counts from the next one.` : null
  return [meaning, when].filter(Boolean).join(' ') || null
}
