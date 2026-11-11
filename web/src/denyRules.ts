import { isOneOf, isRecord, isUuid } from './jsonValues.ts'
import { compareTimestamps } from './timestampOrder.ts'

export type RuleScope = 'global' | 'project' | 'agent'
export type RuleKind = 'tool' | 'shell' | 'path' | 'network'
export type RuleEffect = 'deny' | 'allow' | 'ask'
export type RulePathAccess = 'read' | 'write' | 'read_write'

export type DenyRule = {
  id: string | null
  scope: RuleScope
  projectId: string | null
  agentId: string | null
  kind: RuleKind
  effect: RuleEffect
  access: RulePathAccess | null
  pattern: string
  note: string
  enabled: boolean
  position: number
  defaultKey: string | null
  source: 'settings' | 'project_file'
  revision: number
  createdAt: string | null
  updatedAt: string | null
  validationError: string | null
}

export type ParserStatus = { available: boolean; error: string | null }
/** `canEditGlobal`: whether the caller (an Administrator) may add, change or delete Global rules. Everyone manages
 * the rules of their own agents and projects. */
export type DenyRuleList = { rules: DenyRule[]; canEditGlobal: boolean; parser: ParserStatus; knownTools: string[] }

const scopes: readonly RuleScope[] = ['global', 'project', 'agent']
const kinds: readonly RuleKind[] = ['tool', 'shell', 'path', 'network']
const effects: readonly RuleEffect[] = ['deny', 'allow', 'ask']
const accesses: readonly RulePathAccess[] = ['read', 'write', 'read_write']
const MAX_PATTERN_LENGTH = 1000
const MAX_NOTE_LENGTH = 2000
const MAX_POSITION = 1_000_000

/** A response the page cannot read: what happened and what to do, instead of "Invalid rules response." */
const unreadable = 'The rules could not be read: the server’s answer was not in the expected form. Reload the page; if it keeps happening, the web app and the server are different versions.'

const optionalId = (value: unknown) => value === null || isUuid(value)
const optionalText = (value: unknown, maximum: number) => value === null || typeof value === 'string' && value.length <= maximum
const optionalTimestamp = (value: unknown) => value === null || typeof value === 'string' && Number.isFinite(Date.parse(value))

export function readDenyRule(value: unknown): DenyRule {
  if (!isRecord(value)) throw new Error(unreadable)
  const rule = value
  const valid = optionalId(rule.id) && isOneOf(scopes, rule.scope) && optionalId(rule.projectId) && optionalId(rule.agentId) &&
    isOneOf(kinds, rule.kind) && isOneOf(effects, rule.effect) &&
    (rule.access === null ? rule.kind !== 'path' : isOneOf(accesses, rule.access) && rule.kind === 'path') &&
    typeof rule.pattern === 'string' && rule.pattern.length >= 1 && rule.pattern.length <= MAX_PATTERN_LENGTH &&
    typeof rule.note === 'string' && rule.note.length <= MAX_NOTE_LENGTH && typeof rule.enabled === 'boolean' &&
    Number.isSafeInteger(rule.position) && Number.isSafeInteger(rule.revision) && (rule.revision as number) >= 0 &&
    optionalText(rule.defaultKey, 100) && (rule.source === 'settings' || rule.source === 'project_file') &&
    optionalTimestamp(rule.createdAt) && optionalTimestamp(rule.updatedAt) && optionalText(rule.validationError, 4000) &&
    (rule.scope === 'global' ? rule.agentId === null && rule.projectId === null
      : rule.scope === 'agent' ? rule.agentId !== null && rule.projectId === null
        : rule.projectId !== null && rule.agentId === null) &&
    (rule.source === 'project_file' || rule.id !== null)
  if (!valid) throw new Error(unreadable)
  return rule as DenyRule
}

export function readDenyRuleList(value: unknown): DenyRuleList {
  if (!isRecord(value) || !Array.isArray(value.rules) || typeof value.canEditGlobal !== 'boolean' || !isRecord(value.parser) ||
    !Array.isArray(value.knownTools))
    throw new Error(unreadable)
  const parser = value.parser
  if (typeof parser.available !== 'boolean' || !optionalText(parser.error, 4000) ||
    !value.knownTools.every(tool => typeof tool === 'string' && /^[a-z][a-z0-9_]{0,63}$/.test(tool)))
    throw new Error(unreadable)
  return { rules: value.rules.map(readDenyRule), canEditGlobal: value.canEditGlobal, parser: parser as ParserStatus, knownTools: value.knownTools as string[] }
}

export type RuleGroup = { key: string; scope: RuleScope; title: string; description: string; rules: DenyRule[] }

// Server timestamps trim trailing fractional zeros, so their text order is not chronological.
// Rules from a project file have no creation time and sort first, as before.
const compareCreated = (left: string | null, right: string | null) =>
  left === null || right === null ? (left === null ? 0 : 1) - (right === null ? 0 : 1) : compareTimestamps(left, right)

function readNamed(value: unknown, what: 'projects' | 'agents'): { id: string; name: string }[] {
  const invalid = () => new Error(`Invalid ${what} response.`)
  if (!Array.isArray(value)) throw invalid()
  return value.map(item => {
    if (!isRecord(item) || !isUuid(item.id) || typeof item.name !== 'string' || item.name.length === 0) throw invalid()
    return { id: item.id, name: item.name }
  })
}

/** The names of the caller's projects (GET /api/projects), for rule scopes; anything else in the response is ignored. */
export const readRuleProjects = (value: unknown) => readNamed(value, 'projects')

/** The names of the caller's agents (GET /api/agents), where the page is not handed them (Account → Rules). */
export const readRuleAgents = (value: unknown) => readNamed(value, 'agents')

/** Whether the viewer may edit, disable or delete this rule here: a rule saved in Harness (not a project's
 * `.harness/rules` file, not a reserved kind), and a Global one only for an Administrator. */
export const canEditRule = (rule: Pick<DenyRule, 'scope' | 'source' | 'kind' | 'effect'>, canEditGlobal: boolean) =>
  rule.source === 'settings' && rule.kind !== 'network' && rule.effect !== 'ask' && (rule.scope !== 'global' || canEditGlobal)

/** The scopes the editor offers: Global only to someone who may write Global rules. */
export const ruleScopeChoices = (canEditGlobal: boolean): { value: RuleScope; label: string }[] => [
  ...(canEditGlobal ? [{ value: 'global' as const, label: 'Global: every account' }] : []),
  { value: 'agent', label: 'Agent: one of your agents' },
  { value: 'project', label: 'Project: one of your projects' },
]

/** Rules grouped by scope in evaluation order: global, then projects, then agents. */
export function groupRules(
  rules: readonly DenyRule[],
  agents: readonly { id: string; name: string }[],
  projects: readonly { id: string; name: string }[] = [],
): RuleGroup[] {
  const groups = new Map<string, RuleGroup>()
  groups.set('global', { key: 'global', scope: 'global', title: 'Global', description: 'Every account’s agents and conversations.', rules: [] })
  const ordered = [...rules].sort((left, right) => scopes.indexOf(left.scope) - scopes.indexOf(right.scope) ||
    (left.projectId ?? left.agentId ?? '').localeCompare(right.projectId ?? right.agentId ?? '') ||
    left.position - right.position || compareCreated(left.createdAt, right.createdAt))
  for (const rule of ordered) {
    const key = rule.scope === 'global' ? 'global' : `${rule.scope}:${rule.projectId ?? rule.agentId}`
    let group = groups.get(key)
    if (!group) {
      const agent = agents.find(item => item.id === rule.agentId)
      group = rule.scope === 'agent'
        ? { key, scope: 'agent', title: `Agent: ${agent?.name ?? 'unknown agent'}`, description: 'Only this agent of yours.', rules: [] }
        : { key, scope: 'project', title: `Project: ${projects.find(item => item.id === rule.projectId)?.name ?? `unknown project ${rule.projectId!.slice(0, 8)}`}`,
          description: 'Coding conversations in this project of yours.', rules: [] }
      groups.set(key, group)
    }
    group.rules.push(rule)
  }
  return [...groups.values()]
}

export type RuleDraft = {
  scope: RuleScope
  agentId: string
  projectId: string
  kind: 'tool' | 'shell' | 'path'
  effect: 'deny' | 'allow'
  access: RulePathAccess
  pattern: string
  note: string
  enabled: boolean
  position: string
}

/** A new rule starts Global for an Administrator and on one of the viewer's own agents for everyone else. */
export const emptyRuleDraft = (canEditGlobal = true): RuleDraft => ({
  scope: canEditGlobal ? 'global' : 'agent', agentId: '', projectId: '', kind: 'shell', effect: 'deny', access: 'read_write',
  pattern: '', note: '', enabled: true, position: '',
})

export function ruleDraft(rule: DenyRule): RuleDraft {
  if (rule.kind === 'network' || rule.effect === 'ask') throw new Error('Reserved rules cannot be edited here.')
  return {
    scope: rule.scope, agentId: rule.agentId ?? '', projectId: rule.projectId ?? '', kind: rule.kind, effect: rule.effect,
    access: rule.access ?? 'read_write', pattern: rule.pattern, note: rule.note, enabled: rule.enabled, position: String(rule.position),
  }
}

/** The request body for POST /api/rules or, with a revision, PUT /api/rules/{id}. */
export function ruleRequestBody(draft: RuleDraft, expectedRevision?: number) {
  // The server refuses surrounding whitespace; a pasted pattern often carries it, so it is trimmed here.
  const pattern = draft.pattern.trim()
  if (pattern.length === 0 || pattern.length > MAX_PATTERN_LENGTH || /[\r\n]/.test(pattern))
    throw new Error(`Enter a one-line pattern of up to ${MAX_PATTERN_LENGTH} characters.`)
  if (draft.note.length > MAX_NOTE_LENGTH) throw new Error(`Notes are limited to ${MAX_NOTE_LENGTH} characters.`)
  if (draft.scope === 'agent' && !isUuid(draft.agentId)) throw new Error('Choose the agent this rule applies to.')
  if (draft.scope === 'project' && !isUuid(draft.projectId)) throw new Error('Choose the project this rule applies to.')
  let position: number | undefined
  if (draft.position.trim() !== '') {
    position = Number(draft.position)
    if (!Number.isSafeInteger(position) || position < 0 || position > MAX_POSITION)
      throw new Error(`Order must be a whole number from 0 to ${MAX_POSITION}.`)
  }
  return {
    scope: draft.scope,
    agentId: draft.scope === 'agent' ? draft.agentId : null,
    projectId: draft.scope === 'project' ? draft.projectId : null,
    kind: draft.kind,
    effect: draft.effect,
    access: draft.kind === 'path' ? draft.access : null,
    pattern,
    note: draft.note,
    enabled: draft.enabled,
    ...(position === undefined ? {} : { position }),
    ...(expectedRevision === undefined ? {} : { expectedRevision }),
  }
}

export type RuleEvaluationDenial = {
  subjectKind: string
  subject: string
  construct: string
  reason: string
  suggestion: string
  uncertain: boolean
  scope: RuleScope | null
  rule: DenyRule | null
}
export type RuleEvaluationMatch = { subjectKind: string; subject: string; scope: RuleScope; match: 'definite' | 'possible'; rule: DenyRule }
export type RuleEvaluation = {
  allowed: boolean
  analysed: boolean
  denials: RuleEvaluationDenial[]
  matches: RuleEvaluationMatch[]
  commands: { argv: string[]; dynamic: boolean[]; origin: string }[] | null
  paths: { path: string; access: RulePathAccess; construct: string; origin: string }[] | null
  opaque: { construct: string; source: string; suggestion: string; origin: string }[] | null
  parser: ParserStatus
}

const strings = (value: unknown): value is string[] => Array.isArray(value) && value.every(item => typeof item === 'string')

export function readRuleEvaluation(value: unknown): RuleEvaluation {
  const invalid = () => new Error('Invalid rule evaluation response.')
  if (!isRecord(value) || typeof value.allowed !== 'boolean' || typeof value.analysed !== 'boolean' ||
    !Array.isArray(value.denials) || !Array.isArray(value.matches) || !isRecord(value.parser)) throw invalid()
  const denials = value.denials.map(item => {
    if (!isRecord(item) || typeof item.subjectKind !== 'string' || typeof item.subject !== 'string' ||
      typeof item.construct !== 'string' || typeof item.reason !== 'string' || typeof item.suggestion !== 'string' ||
      typeof item.uncertain !== 'boolean' || !(item.scope === null || isOneOf(scopes, item.scope))) throw invalid()
    return { ...item, rule: item.rule === null ? null : readDenyRule(item.rule) } as RuleEvaluationDenial
  })
  const matches = value.matches.map(item => {
    if (!isRecord(item) || typeof item.subjectKind !== 'string' || typeof item.subject !== 'string' ||
      !isOneOf(scopes, item.scope) || item.match !== 'definite' && item.match !== 'possible') throw invalid()
    return { ...item, rule: readDenyRule(item.rule) } as RuleEvaluationMatch
  })
  const list = <T>(raw: unknown, check: (item: Record<string, unknown>) => boolean): T[] | null => {
    if (raw === null || raw === undefined) return null
    if (!Array.isArray(raw) || !raw.every(item => isRecord(item) && check(item))) throw invalid()
    return raw as T[]
  }
  const commands = list<RuleEvaluation['commands'] extends (infer T)[] | null ? T : never>(value.commands, item =>
    strings(item.argv) && Array.isArray(item.dynamic) && item.dynamic.length === item.argv.length &&
    item.dynamic.every(flag => typeof flag === 'boolean') && typeof item.origin === 'string')
  const paths = list<RuleEvaluation['paths'] extends (infer T)[] | null ? T : never>(value.paths, item =>
    typeof item.path === 'string' && isOneOf(accesses, item.access) && typeof item.construct === 'string' && typeof item.origin === 'string')
  const opaque = list<RuleEvaluation['opaque'] extends (infer T)[] | null ? T : never>(value.opaque, item =>
    typeof item.construct === 'string' && typeof item.source === 'string' && typeof item.suggestion === 'string' && typeof item.origin === 'string')
  if (value.allowed !== (denials.length === 0) || typeof value.parser.available !== 'boolean' || !optionalText(value.parser.error, 4000))
    throw invalid()
  return { allowed: value.allowed, analysed: value.analysed, denials, matches, commands, paths, opaque, parser: value.parser as ParserStatus }
}

export type EvaluationDraft = { subject: 'command' | 'tool' | 'path'; text: string; access: RulePathAccess; agentId: string }

/** The POST /api/rules/evaluate body. With `projectId`, that project's rules apply as well. */
export function evaluationRequestBody(draft: EvaluationDraft, projectId: string | null = null) {
  if (draft.text.length === 0) throw new Error(draft.subject === 'tool' ? 'Choose a tool to test.' : `Enter a ${draft.subject} to test.`)
  if (draft.agentId !== '' && !isUuid(draft.agentId)) throw new Error('Choose a listed agent.')
  if (projectId !== null && !isUuid(projectId)) throw new Error('The project filter is not a valid project.')
  const agentId = draft.agentId === '' ? null : draft.agentId
  const scope = projectId === null ? { agentId } : { agentId, projectId }
  return draft.subject === 'command' ? { ...scope, command: draft.text }
    : draft.subject === 'tool' ? { ...scope, tool: draft.text }
      : { ...scope, path: draft.text, access: draft.access }
}

export const ruleKindLabel = (rule: Pick<DenyRule, 'kind' | 'access'>) =>
  rule.kind === 'path' ? `path · ${rule.access === 'read_write' ? 'read & write' : rule.access}` : rule.kind
