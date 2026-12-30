import assert from 'node:assert/strict'
import test from 'node:test'
import { writesText, type TypedKey } from './typeToMessage.ts'

const typed = (key: string, press: Partial<TypedKey> = {}): boolean => writesText({
  key, ctrlKey: false, altKey: false, metaKey: false, altGraph: false, composing: false, taken: false, ...press,
})

test('characters start the message, also ones of two code units and the ones a dead key begins', () => {
  for (const key of ['a', 'Z', '7', '/', '?', 'é', 'я', 'あ', '😀', 'Dead']) assert.equal(typed(key), true, key)
})

test('keys that scroll, move, press or close do not', () => {
  for (const key of [' ', 'Enter', 'Tab', 'Escape', 'Backspace', 'Delete', 'ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown', 'F5', 'Shift', 'CapsLock', 'Unidentified'])
    assert.equal(typed(key), false, key)
})

test('shortcuts stay shortcuts; characters that need AltGr are characters', () => {
  assert.equal(typed('c', { ctrlKey: true }), false)
  assert.equal(typed('c', { metaKey: true }), false)
  assert.equal(typed('a', { altKey: true }), false)
  assert.equal(typed('@', { ctrlKey: true, altKey: true, altGraph: true }), true)
  assert.equal(typed('@', { metaKey: true, altGraph: true }), false)
})

test('an input method starts the message although its key names no character', () => {
  assert.equal(typed('Process'), true)
  assert.equal(typed('Unidentified', { composing: true }), true)
})

test('a key something on the page already used is left alone', () => {
  assert.equal(typed('a', { taken: true }), false)
})
