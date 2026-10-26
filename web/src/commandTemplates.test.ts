import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import {
  commandTemplateDeletePath,
  commandTemplateFailure,
  commandTemplatePath,
  commandTemplateSaveBody,
  commandTemplateTarget,
  decodeCommandTemplate,
  decodeCommandTemplates,
  upsertCommandTemplate,
  type CommandTemplate,
} from './commandTemplates.ts'

const template: CommandTemplate = {
  id: '10000000-0000-0000-0000-000000000001', name: 'review', content: '---\ndescription: Review\n---\nReview $ARGUMENTS',
  revision: 2, description: 'Review', argumentHint: null, agent: null, model: null, subagent: false,
  createdAt: '2026-10-26T10:00:00Z', updatedAt: '2026-10-26T11:00:00Z',
}

test('decodes templates and keeps every contract field', () => {
  assert.deepEqual(decodeCommandTemplate(structuredClone(template)), template)
  const delegated = { ...template, id: 'id-2', name: 'plan', agent: 'Planner', model: 'model-x', subagent: true, argumentHint: '[goal]' }
  assert.deepEqual(decodeCommandTemplates([template, delegated]), [template, delegated])
})

test('rejects malformed or duplicate templates', () => {
  for (const change of [{ id: '' }, { name: 'Review' }, { name: 'a'.repeat(33) }, { content: '' }, { revision: 0 }, { revision: 1.5 },
    { revision: '2' }, { description: 4 }, { description: '' }, { argumentHint: [] }, { agent: false }, { model: 1 },
    { subagent: 'false' }, { createdAt: 'yesterday' }, { updatedAt: null }])
    assert.throws(() => decodeCommandTemplate({ ...template, ...change }), JSON.stringify(change))
  // The server keeps a quoted all-space frontmatter value (`description: "   "`); one such template must not hide the list.
  assert.equal(decodeCommandTemplates([{ ...template, description: '   ' }])[0]!.description, '   ')
  assert.throws(() => decodeCommandTemplates({ templates: [] }))
  assert.throws(() => decodeCommandTemplates([template, template]), /duplicate/)
  assert.throws(() => decodeCommandTemplates([template, { ...template, id: 'other' }]), /duplicate/)
})

test('save bodies validate drafts and guard updates by revision', () => {
  assert.deepEqual(commandTemplateSaveBody({ name: 'review', content: 'Body' }, null), { name: 'review', content: 'Body' })
  assert.deepEqual(commandTemplateSaveBody({ name: 'review', content: 'Body' }, 3), { name: 'review', content: 'Body', expectedRevision: 3 })
  assert.throws(() => commandTemplateSaveBody({ name: 'Review', content: 'Body' }, null), /lowercase/)
  assert.throws(() => commandTemplateSaveBody({ name: '', content: 'Body' }, null), /lowercase/)
  assert.throws(() => commandTemplateSaveBody({ name: 'review', content: ' \n' }, null), /content/)
  assert.throws(() => commandTemplateSaveBody({ name: 'review', content: 'é'.repeat(16_385) }, null), /32,768 bytes/)
  assert.doesNotThrow(() => commandTemplateSaveBody({ name: 'review', content: 'é'.repeat(16_384) }, null))
  assert.equal(commandTemplatePath('a/b'), '/api/command-templates/a%2Fb')
  assert.equal(commandTemplateDeletePath(template), `/api/command-templates/${template.id}?expectedRevision=2`)
})

test('failures keep server sentences and explain stale revisions', () => {
  assert.match(commandTemplateFailure(new ApiError('changed', 409, 'stale_revision'), 'x'), /Reload the templates/)
  assert.equal(commandTemplateFailure(new ApiError('Line 2: unsupported key.', 400), 'x'), 'Line 2: unsupported key.')
  assert.equal(commandTemplateFailure(new ApiError('/stop is a built-in command.', 409, 'command_name_reserved'), 'x'), '/stop is a built-in command.')
  assert.equal(commandTemplateFailure('nope', 'fallback'), 'fallback')
})

test('upserts keep name order and summarize the frontmatter target', () => {
  const alpha = { ...template, id: 'a', name: 'alpha' }
  const zulu = { ...template, id: 'z', name: 'zulu' }
  assert.deepEqual(upsertCommandTemplate([alpha, zulu], template).map((item) => item.name), ['alpha', 'review', 'zulu'])
  assert.deepEqual(upsertCommandTemplate([alpha, template], { ...template, name: 'beta', revision: 3 }).map((item) => [item.name, item.revision]),
    [['alpha', 2], ['beta', 3]])
  assert.equal(commandTemplateTarget(template), 'Agent: the conversation’s · Model: the conversation’s')
  assert.equal(commandTemplateTarget({ agent: 'Planner', model: 'model-x', subagent: true }),
    'Agent: Planner · Model: model-x · Runs as a subagent in a new conversation')
})
