import assert from 'node:assert/strict'
import test from 'node:test'
import { copyText } from './copyText.ts'

function page(result: boolean | Error) {
  const events: string[] = []
  const holder = { value: '', style: {} as Record<string, string>, setAttribute() {}, select() { events.push('select') }, remove() { events.push('remove') } }
  const document = {
    activeElement: { focus() { events.push('refocus') } },
    body: { appendChild() { events.push('append') } },
    createElement: () => holder,
    execCommand(command: string) { events.push(command); if (result instanceof Error) throw result; return result },
  }
  return { document: document as unknown as Document, holder, events }
}

test('copies through the asynchronous clipboard when the browser offers it', async () => {
  const written: string[] = []
  assert.equal(await copyText('hello', { clipboard: { writeText: async (text) => { written.push(text) } }, document: undefined }), true)
  assert.deepEqual(written, ['hello'])
})

test('falls back to the selection copy outside a secure context or when the clipboard refuses, and restores focus', async () => {
  const insecure = page(true)
  assert.equal(await copyText('code', { clipboard: undefined, document: insecure.document }), true)
  assert.equal(insecure.holder.value, 'code')
  assert.deepEqual(insecure.events, ['append', 'select', 'copy', 'remove', 'refocus'])
  const refused = page(true)
  assert.equal(await copyText('x', { clipboard: { writeText: async () => { throw new Error('denied') } }, document: refused.document }), true)
  assert.deepEqual(refused.events, ['append', 'select', 'copy', 'remove', 'refocus'])
})

test('reports a copy the browser would not make', async () => {
  assert.equal(await copyText('x', { clipboard: undefined, document: page(false).document }), false)
  assert.equal(await copyText('x', { clipboard: undefined, document: page(new Error('blocked')).document }), false)
  assert.equal(await copyText('x', { clipboard: undefined, document: undefined }), false)
})

test('a clipboard refusal after unmount does not attempt another copy or change focus', async () => {
  const fixture = page(true)
  const controller = new AbortController()
  const pending = copyText('hello', { clipboard: { writeText: async () => { throw new Error('refused') } },
    document: fixture.document }, controller.signal)
  controller.abort()
  assert.equal(await pending, false)
  assert.deepEqual(fixture.events, [])
})

test('selection fallback runs inside the focused dialog', async () => {
  const fixture = page(true)
  Object.assign(fixture.document.activeElement!, { closest: (selector: string) => {
    assert.equal(selector, 'dialog[open]')
    return { appendChild() { fixture.events.push('dialog') } }
  } })
  assert.equal(await copyText('hello', { document: fixture.document }), true)
  assert.deepEqual(fixture.events, ['dialog', 'select', 'copy', 'remove', 'refocus'])
})
