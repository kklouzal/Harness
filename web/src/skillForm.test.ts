import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import {
  decodeSkillPage, describeSkillRetention, documentFromForm, emptySkillForm, formFromDocument, libraryListPath, renderSkillBody,
  decodeSkillDetail, SKILL_BODY_MAX_BYTES, skillParts, skillSaveReceipt, validateSkillForm, type SkillDocument,
} from './skillLibrary.ts'
import { MAX_ATTACHED_SKILLS, movePickerIndex, skillPickerPath, skillPickerUnavailable, withSkill } from './skillChips.ts'
import { createTurnRequest, decodeComposerSession } from './composerSession.ts'
import { renderedMessageEqual } from './transcriptMessageEquality.ts'
import { turnEditRequest } from './turnEdit.ts'

const document: SkillDocument = {
  title: 'Rotate the logs', summary: 'Keeps the disk from filling.', useWhen: 'Disk use passes 80 %.',
  requires: [], procedure: ['Run `logrotate -f /etc/logrotate.conf`.', 'Check `df -h`.'], avoid: ['Deleting active logs.'],
  verify: ['Disk use is below 70 %.'], capabilityRequirements: ['Shell access'],
}

test('the form has one box per part of a stored skill document, with the learned limits', () => {
  assert.deepEqual(skillParts.map(part => part.key), ['title', 'summary', 'useWhen', 'requires', 'procedure', 'avoid', 'verify', 'capabilityRequirements'])
  assert.deepEqual(skillParts.filter(part => part.required).map(part => part.key), ['title', 'summary', 'useWhen', 'procedure', 'verify'])
  assert.deepEqual(skillParts.map(part => part.max), [160, 600, 1000, 2000, 2000, 2000, 2000, 2000])
  assert.ok(skillParts.every(part => part.help.length > 0))
})

test('a form and a document convert both ways; list parts are one item per line, blank lines dropped', () => {
  assert.deepEqual(documentFromForm(formFromDocument(document)), document)
  const form = { ...formFromDocument(document), procedure: '  First step  \n\n\nSecond step\n', title: '  Rotate the logs ' }
  assert.deepEqual(documentFromForm(form).procedure, ['First step', 'Second step'])
  assert.equal(documentFromForm(form).title, 'Rotate the logs')
})

test('the rendered text is exactly what the server delivers (SkillContract.Render)', () => {
  assert.equal(renderSkillBody(document), [
    '# Rotate the logs', '', 'Keeps the disk from filling.', '', '## Use when', 'Disk use passes 80 %.', '',
    '## Procedure', '- Run `logrotate -f /etc/logrotate.conf`.', '- Check `df -h`.', '',
    '## Avoid', '- Deleting active logs.', '', '## Verification', '- Disk use is below 70 %.', '',
    '## Capability requirements', '- Shell access'].join('\n'))
})

test('validation names each part that breaks a rule, and counts the bytes agents receive', () => {
  const empty = validateSkillForm(emptySkillForm)
  assert.deepEqual(Object.keys(empty.errors).sort(), ['procedure', 'summary', 'title', 'useWhen', 'verify'])
  assert.equal(validateSkillForm(formFromDocument(document)).errors.title, undefined)
  assert.deepEqual(validateSkillForm(formFromDocument(document)).errors, {})
  assert.match(validateSkillForm({ ...formFromDocument(document), title: 'x'.repeat(161) }).errors.title!, /at most 160/)
  const lines = (count: number) => Array.from({ length: count }, (_, index) => `a${index}`).join('\n')
  assert.deepEqual(validateSkillForm({ ...formFromDocument(document), avoid: lines(400) }).errors, {})
  assert.match(validateSkillForm({ ...formFromDocument(document), avoid: lines(401) }).errors.avoid!, /at most 400 lines/)
  // Characters are Unicode scalar values, as on the server: an emoji is one.
  assert.equal(validateSkillForm({ ...formFromDocument(document), title: '😀'.repeat(160) }).errors.title, undefined)
  assert.equal(validateSkillForm(formFromDocument(document)).bytes, new TextEncoder().encode(renderSkillBody(document)).length)
})

/** A document whose text is exactly `bytes` UTF-8 bytes, most of them in letters of three bytes. */
function sizedDocument(bytes: number): SkillDocument {
  const size = (candidate: SkillDocument) => new TextEncoder().encode(renderSkillBody(candidate)).length
  const procedure: string[] = []
  while (size({ ...document, procedure: [...procedure, '界'.repeat(500)] }) <= bytes - 100) procedure.push('界'.repeat(500))
  return { ...document, procedure: [...procedure, 'y'.repeat(bytes - size({ ...document, procedure: [...procedure, ''] }))] }
}

test('a skill of your own holds 64 KiB of text to the byte, and the page reads it back', () => {
  assert.equal(SKILL_BODY_MAX_BYTES, 65_536)
  for (const [bytes, tooLarge] of [[8192, false], [8193, false], [65_536, false], [65_537, true]] as const) {
    const sized = sizedDocument(bytes)
    const checked = validateSkillForm(formFromDocument(sized))
    assert.deepEqual([checked.bytes, checked.tooLarge, checked.errors], [bytes, tooLarge, {}])
    const id = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    const detail = { id, revision: 1, status: 'active', body: renderSkillBody(sized), validation: 'user_authored', originAgentId: null,
      originAgentName: null, document: sized, origin: 'user' }
    if (tooLarge) assert.throws(() => decodeSkillDetail(detail, id))
    else assert.deepEqual(decodeSkillDetail(detail, id).document, sized)
  }
})

test('the Library lists one tab at a time and an own skill has no removal date', () => {
  assert.equal(libraryListPath(null, { status: 'active', query: 'logs' }, 'user'), '/api/skills?status=active&query=logs&origin=user')
  assert.equal(libraryListPath(null, { status: null, query: '' }, 'learned'), '/api/skills?origin=learned')
  assert.equal(describeSkillRetention({ status: 'active', expiresAt: null }, Date.now(), String), null)
  const page = decodeSkillPage({ skills: [{ id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', title: 'Mine', status: 'active', revision: 2, retirementReason: null,
    originAgentId: null, originAgentName: null, expiresAt: null, origin: 'user' }], hasMore: false, nextCursor: null,
  counts: { active: 1, shadow: 0, retired: 0 }, originCounts: { user: 1, learned: 4 } }, null)
  assert.deepEqual(page.originCounts, { user: 1, learned: 4 })
  assert.throws(() => decodeSkillPage({ skills: [{ id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', title: 'x', status: 'active', revision: 1, retirementReason: null,
    originAgentId: null, originAgentName: null, origin: 'someone' }], hasMore: false, nextCursor: null }, null))
})

const chip = (n: number) => ({ id: `${n}${n}${n}${n}${n}${n}${n}${n}-aaaa-4aaa-8aaa-aaaaaaaaaaaa`, title: `Skill ${n}`, origin: 'user' as const })

test('a message carries at most three skills, each once, and the picker says why one cannot be chosen', () => {
  assert.equal(MAX_ATTACHED_SKILLS, 3)
  let staged = withSkill([], chip(1))
  staged = withSkill(staged, chip(1))
  assert.deepEqual(staged, [chip(1)])
  staged = withSkill(withSkill(staged, chip(2)), chip(3))
  assert.equal(withSkill(staged, chip(4)).length, 3)
  assert.equal(skillPickerUnavailable(staged, chip(1).id), 'Already attached')
  assert.match(skillPickerUnavailable(staged, chip(4).id)!, /at most 3 skills/)
  assert.equal(skillPickerUnavailable([chip(1)], chip(4).id), null)
})

test('the picker searches attachable skills by tab, and the arrow keys wrap', () => {
  assert.equal(skillPickerPath('', 'all'), '/api/skills?attachable=true')
  assert.equal(skillPickerPath('  deploy ', 'learned'), '/api/skills?attachable=true&query=deploy&origin=learned')
  assert.equal(skillPickerPath('deploy', 'learned', chip(1).id), `/api/skills?attachable=true&query=deploy&origin=learned&after=${chip(1).id}`)
  assert.throws(() => skillPickerPath('', 'all', 'invalid'), /cursor/)
  assert.equal(movePickerIndex(-1, 1, 3), 0)
  assert.equal(movePickerIndex(-1, -1, 3), 2)
  assert.equal(movePickerIndex(2, 1, 3), 0)
  assert.equal(movePickerIndex(0, -1, 3), 2)
  assert.equal(movePickerIndex(0, 1, 0), -1)
})

test('attached skills travel with the turn: queue and turn requests, the saved session, edits and the transcript', () => {
  assert.deepEqual(createTurnRequest({ id: 'turn-1', content: 'Hello', skills: [chip(1), chip(2)] }),
    { content: 'Hello', requestId: 'turn-1', skillIds: [chip(1).id, chip(2).id] })
  assert.deepEqual(createTurnRequest({ id: 'turn-1', content: 'Hello' }), { content: 'Hello', requestId: 'turn-1' })
  const session = decodeComposerSession(JSON.stringify({ version: 2, drafts: {}, conversations: { c1: { agentId: 'a1', title: 'Talk' } },
    queues: { c1: [{ id: 'turn-1', content: 'Hello', phase: 'pending', skills: [chip(1), { id: 'not-a-skill' }] }] } }))
  assert.deepEqual(session.queues.c1![0]!.skills, [chip(1)])
  assert.deepEqual(turnEditRequest({ conversationId: 'c1', runId: 'r1', messageId: 'm1', createdAt: '', hiddenTurns: 1, attachments: 0,
    previousDraft: '', requestId: 'q1', coding: false }, 'Again', [chip(2).id]), { runId: 'r1', content: 'Again', requestId: 'q1', skillIds: [chip(2).id] })
  const message = { id: 'm1', conversationId: 'c1', runId: 'r1', runSequence: 0, role: 'user' as const, content: 'x', createdAt: 't', skills: [chip(1)] }
  assert.equal(renderedMessageEqual(message, { ...message, skills: [chip(1)] }), true)
  assert.equal(renderedMessageEqual(message, { ...message, skills: [chip(2)] }), false)
  assert.equal(renderedMessageEqual(message, { ...message, skills: undefined }), false)
})

test('unsent skill pills are kept in the composer session like the draft, and leave with their conversation', async () => {
  const { encodeComposerSession } = await import('./composerSession.ts')
  const { removeConversationsFromComposerSession } = await import('./unsentWork.ts')
  const session = { drafts: { c1: 'Draft' }, queues: {}, conversations: { c1: { agentId: 'a1', title: 'Talk' } }, skills: { c1: [chip(1), chip(2)], c2: [] } }
  const restored = decodeComposerSession(encodeComposerSession(session))
  assert.deepEqual(restored.skills, { c1: [chip(1), chip(2)] })
  assert.equal(restored.drafts.c1, 'Draft')
  assert.deepEqual(decodeComposerSession(JSON.stringify({ version: 2, drafts: {}, queues: {}, conversations: {},
    skills: { c1: [chip(1), { id: 'x' }, chip(2), chip(3), chip(4)] } })).skills, { c1: [chip(1), chip(2), chip(3)] })
  assert.equal(removeConversationsFromComposerSession(restored, ['c1']).skills, undefined)
})

// An attached skill is never held back any more: one that does not fit goes as a card that the agent reads (SkillForms on the server).
test('the picker says what happens to attached skills that a small context cannot take whole', async () => {
  const { attachedSizeNote } = await import('./skillChips.ts')
  const sized = (n: number, bytes: number) => ({ ...chip(n), bytes })
  assert.equal(attachedSizeNote([]), null)
  assert.equal(attachedSizeNote([sized(1, 8400), sized(2, 8400)]), null)
  assert.equal(attachedSizeNote([sized(1, 24 * 1024)]), null)
  assert.equal(attachedSizeNote([sized(1, 40_000)]),
    'This skill is 40 KiB. If that does not fit the model’s context, the agent gets a short card for it and reads the text itself.')
  assert.equal(attachedSizeNote([sized(1, 8400), sized(2, 60_000), chip(3)]),
    'Together these skills are 67 KiB. If that does not fit the model’s context, the agent gets a short card for the largest and reads the text itself.')
  assert.equal(attachedSizeNote([chip(1), chip(2), chip(3)]), null)
})

test('Edit and resend offers a sent message’s attachable skills, at most three, and names what it left out', async () => {
  const { editedTurnSkills } = await import('./skillChips.ts')
  // Steering delivered to the run joined a fourth and fifth skill to the message the person now edits.
  const sent = [chip(1), chip(2), chip(3), chip(4), chip(5)]
  assert.deepEqual(editedTurnSkills(sent), { staged: [chip(1), chip(2), chip(3)],
    note: '“Skill 4” and “Skill 5” are left out: a message carries at most 3 skills.' })
  // A skill retired since it was attached is not offered again, and the note says so.
  const retired = { ...chip(2), attachable: false }
  assert.deepEqual(editedTurnSkills([chip(1), retired, { ...chip(3), attachable: true }]), { staged: [chip(1), { ...chip(3), attachable: true }],
    note: '“Skill 2” was retired in the Skill Library, so the edited message does not carry it.' })
  assert.deepEqual(editedTurnSkills([chip(1)]), { staged: [chip(1)], note: null })
  assert.deepEqual(editedTurnSkills(undefined), { staged: [], note: null })
  const workspace = readFileSync(new URL('./ChatWorkspace.tsx', import.meta.url), 'utf8').replaceAll('\r\n', '\n')
  assert.match(workspace, /const offered = editedTurnSkills\(message\.skills\)\n\s*setStagedSkills\(conversationId, offered\.staged\)/)
  assert.match(readFileSync(new URL('./ChatComposer.tsx', import.meta.url), 'utf8'), /\{skillNote && <p className="attachment-notice" role="status">\{skillNote\}<\/p>\}/)
})

test('a skill_unavailable refusal names every refused skill, a deleted one by its pill', async () => {
  const { skillRefusalText, isSkillChip } = await import('./skillChips.ts')
  const { ApiError } = await import('./appApi.ts')
  const refusal = (unavailableSkills: unknown) => new ApiError('server words', 409, 'skill_unavailable', { code: 'skill_unavailable', unavailableSkills })
  // Retired: the server's title; deleted: none on the server, so the pill's.
  assert.equal(skillRefusalText(refusal([{ id: chip(1).id, title: 'Skill 1' }, { id: chip(2).id, title: null }]), [chip(1), chip(2)]),
    '“Skill 1” and “Skill 2” can no longer be attached (retired or deleted in the Skill Library). Remove them and send again.')
  assert.equal(skillRefusalText(refusal([{ id: chip(3).id, title: null }]), [chip(3)]),
    '“Skill 3” can no longer be attached (retired or deleted in the Skill Library). Remove it and send again.')
  // Nothing to name (too many, or a title nobody knows): the server's own words stand.
  assert.equal(skillRefusalText(refusal([]), [chip(1)]), null)
  assert.equal(skillRefusalText(refusal([{ id: chip(4).id, title: null }]), [chip(1)]), null)
  assert.equal(skillRefusalText(new ApiError('busy', 409, 'conversation_busy'), [chip(1)]), null)
  // A message chip says whether its skill can still be attached.
  assert.equal(isSkillChip({ ...chip(1), attachable: false }), true)
  assert.equal(isSkillChip({ ...chip(1), attachable: 'no' }), false)
  for (const file of ['./ChatWorkspace.tsx', './queuedTurnDispatch.ts'])
    assert.match(readFileSync(new URL(file, import.meta.url), 'utf8'), /skillRefusalText\(reason, /)
  assert.match(readFileSync(new URL('./ChatTranscript.tsx', import.meta.url), 'utf8'), /Skill: \{skill\.title\} \(retired\)/)
})

test('a skill write receipt distinguishes creation, unchanged edits and unreadable or mismatched replies', () => {
  const id = chip(1).id
  assert.deepEqual(skillSaveReceipt({ id, revision: 1 }, null), { id, changed: true })
  assert.deepEqual(skillSaveReceipt({ id, revision: 1, changed: false }, id), { id, changed: false })
  assert.equal(skillSaveReceipt({ id, revision: 2, changed: true }, chip(2).id), null)
  assert.equal(skillSaveReceipt(undefined, null), null)
  assert.equal(skillSaveReceipt({ id, revision: 2 }, id), null)
})
