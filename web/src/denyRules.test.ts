import assert from 'node:assert/strict'
import test from 'node:test'
import {
  canEditRule, readRuleAgents, readRuleProjects, ruleScopeChoices,
  emptyRuleDraft, evaluationRequestBody, groupRules, readDenyRuleList, readRuleEvaluation, ruleDraft, ruleRequestBody,
  type DenyRule,
} from './denyRules.ts'

const agentId = '20000000-0000-4000-8000-000000000002'
const projectId = '30000000-0000-4000-8000-000000000003'
const rule = (overrides: Partial<DenyRule> = {}): DenyRule => ({
  id: '10000000-0000-4000-8000-000000000001', scope: 'global', projectId: null, agentId: null, kind: 'shell', effect: 'deny',
  access: null, pattern: 'git * push * {--force*,-f*} *', note: 'No force pushes.', enabled: true, position: 1,
  defaultKey: 'force-push', source: 'settings', revision: 1, createdAt: '2026-10-26T00:00:00Z', updatedAt: '2026-10-26T00:00:00Z',
  validationError: null, ...overrides,
})
const list = (rules: unknown[], canEditGlobal: unknown = true) => ({ rules, canEditGlobal, parser: { available: true, error: null }, knownTools: ['exec', 'file_read'] })

test('rule lists decode every scope and kind', () => {
  const decoded = readDenyRuleList(list([
    rule(),
    rule({ id: '10000000-0000-4000-8000-000000000004', scope: 'agent', agentId, kind: 'path', access: 'read', pattern: 'secrets/**' }),
    rule({ id: null, scope: 'project', projectId, source: 'project_file', revision: 0, createdAt: null, updatedAt: null, defaultKey: null }),
  ]))
  assert.equal(decoded.rules.length, 3)
  assert.equal(decoded.parser.available, true)
  assert.equal(decoded.canEditGlobal, true)
  assert.equal(readDenyRuleList(list([rule()], false)).canEditGlobal, false)
})
for (const change of [
  { scope: 'team' }, { kind: 'process' }, { effect: 'block' }, { access: 'read' }, { pattern: '' }, { pattern: 'x'.repeat(1001) },
  { scope: 'agent' }, { agentId }, { enabled: 'true' }, { position: 1.5 }, { id: null }, { createdAt: 'yesterday' },
]) {
  test(`malformed rule ${JSON.stringify(change)} is rejected`, () => assert.throws(() => readDenyRuleList(list([rule(change as Partial<DenyRule>)]))))
}
test('a path rule must carry its access', () => {
  assert.throws(() => readDenyRuleList(list([rule({ kind: 'path', access: null })])))
})
test('malformed list envelopes are rejected', () => {
  for (const bad of [null, [], { rules: [] }, { rules: [], canEditGlobal: true, parser: { available: 'yes', error: null }, knownTools: [] },
    { rules: [], canEditGlobal: true, parser: { available: true, error: null }, knownTools: ['Bad Tool'] },
    // Whether the viewer may write Global rules is the server's answer: a list without it is not guessed at.
    { rules: [], parser: { available: true, error: null }, knownTools: [] }, list([], 'yes')])
    assert.throws(() => readDenyRuleList(bad))
})

test('groups follow evaluation order and name agents', () => {
  const groups = groupRules([
    rule({ id: '10000000-0000-4000-8000-000000000005', scope: 'agent', agentId, position: 2 }),
    rule({ id: '10000000-0000-4000-8000-000000000006', scope: 'agent', agentId, position: 1 }),
    rule({ id: '10000000-0000-4000-8000-000000000007', scope: 'project', projectId }),
    rule({ position: 9 }), rule({ id: '10000000-0000-4000-8000-000000000008', position: 3 }),
  ], [{ id: agentId, name: 'Coder' }])
  assert.deepEqual(groups.map(group => group.title), ['Global', 'Project: unknown project 30000000', 'Agent: Coder'])
  assert.deepEqual(groups[0].rules.map(item => item.position), [3, 9])
  assert.deepEqual(groups[2].rules.map(item => item.position), [1, 2])
  assert.deepEqual(groupRules([], []).map(group => group.key), ['global'])
  // A project the caller can list is named, never shown as an ID fragment.
  assert.deepEqual(groupRules([rule({ id: '10000000-0000-4000-8000-000000000007', scope: 'project', projectId })], [],
    [{ id: projectId, name: 'Harness' }]).map(group => group.title), ['Global', 'Project: Harness'])
})

test('rules at the same position keep their creation order, not their timestamp text order', () => {
  // The server trims trailing fractional zeros: a whole second has no fraction, and 'Z' sorts after '.1Z' as text.
  const later = rule({ id: '10000000-0000-4000-8000-000000000011', position: 4, createdAt: '2026-10-01T12:00:00.1Z' })
  const earlier = rule({ id: '10000000-0000-4000-8000-000000000012', position: 4, createdAt: '2026-10-01T12:00:00Z' })
  const fileRule = rule({ id: null, position: 4, source: 'project_file', createdAt: null })
  assert.deepEqual(groupRules([later, earlier, fileRule], [])[0].rules.map(item => item.createdAt), [null, earlier.createdAt, later.createdAt])
})

test('drafts become validated create and update bodies', () => {
  const draft = { ...emptyRuleDraft(), pattern: 'git push *', note: 'Ask first.' }
  assert.deepEqual(ruleRequestBody(draft), {
    scope: 'global', agentId: null, projectId: null, kind: 'shell', effect: 'deny', access: null,
    pattern: 'git push *', note: 'Ask first.', enabled: true,
  })
  const path = ruleRequestBody({ ...draft, scope: 'agent', agentId, kind: 'path', access: 'write', position: '4' }, 3)
  assert.equal(path.access, 'write')
  assert.equal(path.agentId, agentId)
  assert.equal(path.position, 4)
  assert.equal(path.expectedRevision, 3)
  assert.deepEqual(ruleDraft(rule({ scope: 'agent', agentId })).agentId, agentId)
})
for (const [name, change] of [
  ['empty pattern', { pattern: '' }], ['multi-line pattern', { pattern: 'a\nb' }], ['long note', { note: 'x'.repeat(2001) }],
  ['missing agent', { scope: 'agent' }], ['missing project', { scope: 'project', projectId: 'p1' }],
  ['fractional order', { position: '1.5' }], ['negative order', { position: '-1' }],
] as const) {
  test(`invalid draft (${name}) creates no request`, () =>
    assert.throws(() => ruleRequestBody({ ...emptyRuleDraft(), pattern: 'git *', ...change })))
}
test('reserved rules cannot be turned into editable drafts', () => {
  assert.throws(() => ruleDraft(rule({ effect: 'ask' })))
  assert.throws(() => ruleDraft(rule({ kind: 'network' })))
})

test('evaluations decode decisions, parsed commands and opacity', () => {
  const evaluation = readRuleEvaluation({
    allowed: false, analysed: true,
    denials: [{ subjectKind: 'command', subject: 'git push -f', construct: 'script', reason: 'Matches.', suggestion: 'Ask.',
      uncertain: false, scope: 'global', rule: rule() }],
    matches: [{ subjectKind: 'command', subject: 'git push -f', scope: 'global', match: 'definite', rule: rule() }],
    commands: [{ argv: ['git', 'push', '-f'], dynamic: [false, false, false], origin: 'command' }],
    paths: [{ path: 'out', access: 'write', construct: "redirect '>'", origin: 'command' }],
    opaque: [], parser: { available: true, error: null },
  })
  assert.equal(evaluation.commands?.[0].argv.join(' '), 'git push -f')
  assert.equal(evaluation.denials[0].rule?.defaultKey, 'force-push')
  const unparsed = readRuleEvaluation({ allowed: true, analysed: false, denials: [], matches: [], commands: null, paths: null,
    opaque: null, parser: { available: false, error: 'missing' } })
  assert.equal(unparsed.commands, null)
})
test('an evaluation whose verdict contradicts its denials is rejected', () => {
  assert.throws(() => readRuleEvaluation({ allowed: true, analysed: false, denials: [{ subjectKind: 'tool', subject: 'exec',
    construct: 'tool', reason: 'r', suggestion: 's', uncertain: false, scope: 'global', rule: null }], matches: [],
    parser: { available: true, error: null } }))
  assert.throws(() => readRuleEvaluation({ allowed: true, analysed: true, denials: [], matches: [],
    commands: [{ argv: ['a'], dynamic: [], origin: 'command' }], parser: { available: true, error: null } }))
})
test('evaluation requests carry exactly one subject', () => {
  assert.deepEqual(evaluationRequestBody({ subject: 'command', text: 'ls', access: 'read', agentId: '' }), { agentId: null, command: 'ls' })
  assert.deepEqual(evaluationRequestBody({ subject: 'path', text: '.env', access: 'read', agentId }), { agentId, path: '.env', access: 'read' })
  assert.deepEqual(evaluationRequestBody({ subject: 'tool', text: 'exec', access: 'read', agentId: '' }), { agentId: null, tool: 'exec' })
  assert.throws(() => evaluationRequestBody({ subject: 'command', text: '', access: 'read', agentId: '' }))
  assert.throws(() => evaluationRequestBody({ subject: 'command', text: 'ls', access: 'read', agentId: 'not-an-id' }))
})
test('evaluation from a project-filtered view includes that project, so its rules apply', () => {
  const projectId = '20000000-0000-4000-8000-000000000009'
  assert.deepEqual(evaluationRequestBody({ subject: 'command', text: 'ls', access: 'read', agentId: '' }, projectId),
    { agentId: null, projectId, command: 'ls' })
  assert.deepEqual(evaluationRequestBody({ subject: 'path', text: '.env', access: 'write', agentId }, projectId),
    { agentId, projectId, path: '.env', access: 'write' })
  assert.throws(() => evaluationRequestBody({ subject: 'tool', text: '', access: 'read', agentId: '' }, projectId), /Choose a tool to test/)
  assert.throws(() => evaluationRequestBody({ subject: 'tool', text: 'exec', access: 'read', agentId: '' }, 'project'), /not a valid project/)
})

test('project names for rule scopes come from the project list and reject anything else', () => {
  assert.deepEqual(readRuleProjects([{ id: projectId, name: 'Harness', state: 'ready', extra: 1 }]), [{ id: projectId, name: 'Harness' }])
  for (const bad of [null, {}, [{ id: 'x', name: 'A' }], [{ id: projectId, name: '' }], [{ id: projectId }]])
    assert.throws(() => readRuleProjects(bad))
})

test('a pattern is sent without surrounding whitespace, which the server refuses', () => {
  assert.equal(ruleRequestBody({ ...emptyRuleDraft(), pattern: '  git push * ' }).pattern, 'git push *')
  assert.throws(() => ruleRequestBody({ ...emptyRuleDraft(), pattern: '   ' }), /one-line pattern/)
})

test('agent names for Account → Rules come from the agent list', () => {
  assert.deepEqual(readRuleAgents([{ id: agentId, name: 'Coder', systemPrompt: 'Code.' }]), [{ id: agentId, name: 'Coder' }])
  assert.throws(() => readRuleAgents([{ id: agentId, name: '' }]), /Invalid agents response/)
  assert.throws(() => readRuleAgents({ agents: [] }), /Invalid agents response/)
})

test('only someone who may write Global rules is offered the Global scope or a Global rule to edit', () => {
  assert.deepEqual(ruleScopeChoices(true).map(choice => choice.value), ['global', 'agent', 'project'])
  assert.deepEqual(ruleScopeChoices(false).map(choice => choice.value), ['agent', 'project'])
  assert.equal(emptyRuleDraft().scope, 'global')
  assert.equal(emptyRuleDraft(true).scope, 'global')
  assert.equal(emptyRuleDraft(false).scope, 'agent')
  assert.equal(canEditRule(rule(), true), true)
  assert.equal(canEditRule(rule(), false), false)
  // The viewer's own agent and project rules are theirs whatever their role.
  assert.equal(canEditRule(rule({ scope: 'agent', agentId }), false), true)
  assert.equal(canEditRule(rule({ scope: 'project', projectId }), false), true)
  // A project's .harness/rules file and reserved rules are never edited here.
  assert.equal(canEditRule(rule({ id: null, scope: 'project', projectId, source: 'project_file' }), true), false)
  assert.equal(canEditRule(rule({ kind: 'network' }), true), false)
  assert.equal(canEditRule(rule({ effect: 'ask' }), true), false)
})
