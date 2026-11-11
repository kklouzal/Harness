import assert from 'node:assert/strict'
import test from 'node:test'
import { installViewportFit, viewportFit } from './viewportFit.ts'

const visual = (height: number, pageTop = 0, scale = 1, offsetTop = pageTop) => ({ height, offsetTop, pageTop, scale })

test('a layout viewport the person fully sees changes nothing; its own height decides "short"', () => {
  assert.deepEqual(viewportFit({ layoutHeight: 844, visual: visual(844) }), { visible: null, short: false })
  // Android with resizes-content: the layout itself shrinks with the keyboard.
  assert.deepEqual(viewportFit({ layoutHeight: 480, visual: visual(480) }), { visible: null, short: true })
  assert.deepEqual(viewportFit({ layoutHeight: 620, visual: null }), { visible: null, short: true })
})

test('the iOS keyboard: the visible rectangle and its pan are taken, and a short one is short', () => {
  assert.deepEqual(viewportFit({ layoutHeight: 844, visual: visual(420.4, 301.6, 1, 296) }),
    { visible: { height: 420, offsetTop: 296, pageTop: 302 }, short: true })
  assert.deepEqual(viewportFit({ layoutHeight: 1180, visual: visual(800) }),
    { visible: { height: 800, offsetTop: 0, pageTop: 0 }, short: false })
  // Panned with no height change (the keyboard is closing): still followed until the pan is back at the top.
  assert.equal(viewportFit({ layoutHeight: 844, visual: visual(844, 40) }).visible?.pageTop, 40)
})

test('while zoomed in the person pans on purpose: nothing is moved', () => {
  assert.deepEqual(viewportFit({ layoutHeight: 844, visual: visual(300, 200, 2) }), { visible: null, short: false })
  assert.deepEqual(viewportFit({ layoutHeight: 844, visual: visual(0, 0) }), { visible: null, short: false })
})

test('installViewportFit writes the root once per change, per frame, and removes its listeners', () => {
  const listeners = new Map<string, () => void>()
  const viewport = { ...visual(844), addEventListener: (type: string, fn: () => void) => listeners.set('vv:' + type, fn), removeEventListener: (type: string) => listeners.delete('vv:' + type) }
  const attributes = new Set<string>(), properties = new Map<string, string>()
  const frames: (() => void)[] = []
  let writes = 0
  const root = {
    clientHeight: 844,
    toggleAttribute: (name: string, on: boolean) => { writes += 1; if (on) attributes.add(name); else attributes.delete(name) },
    style: { setProperty: (name: string, value: string) => properties.set(name, value), removeProperty: (name: string) => properties.delete(name) },
  }
  const win = {
    document: { documentElement: root }, visualViewport: viewport,
    addEventListener: (type: string, fn: () => void) => listeners.set(type, fn), removeEventListener: (type: string) => listeners.delete(type),
    requestAnimationFrame: (fn: () => void) => frames.push(fn), cancelAnimationFrame: () => undefined,
  }
  const close = installViewportFit(win as unknown as Parameters<typeof installViewportFit>[0])
  assert.deepEqual([...attributes], [])
  assert.equal(properties.size, 0)

  Object.assign(viewport, visual(400, 300))
  listeners.get('vv:resize')!(); listeners.get('vv:scroll')!(); listeners.get('scroll')!()
  assert.equal(frames.length, 1)
  frames.shift()!()
  assert.deepEqual([...attributes].sort(), ['data-viewport-short', 'data-visual-viewport'])
  assert.equal(properties.get('--visual-viewport-height'), '400px')
  assert.equal(properties.get('--visual-viewport-page-top'), '300px')

  const before = writes
  listeners.get('resize')!(); frames.shift()!()
  assert.equal(writes, before, 'an unchanged reading writes nothing')

  Object.assign(viewport, visual(844))
  listeners.get('vv:resize')!(); frames.shift()!()
  assert.deepEqual([...attributes], [])
  assert.equal(properties.size, 0)

  close()
  assert.equal(listeners.size, 0)
})
