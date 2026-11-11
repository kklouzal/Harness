import assert from 'node:assert/strict'
import test from 'node:test'
import { focusTargetAfterCard } from './cardFocus.ts'

test('focus leaves a settled card for the next waiting card, else the message box', () => {
  const leaving = { contains: () => false } as unknown as Element
  const waiting = { name: 'waiting' } as unknown as HTMLElement
  const composer = { name: 'composer' } as unknown as HTMLElement
  const page = (cards: unknown[], message: unknown) => ({
    querySelectorAll: () => cards, querySelector: (selector: string) => selector === '#message' ? message : null,
  }) as unknown as Document
  assert.equal(focusTargetAfterCard(page([leaving, waiting], composer), leaving), waiting)
  assert.equal(focusTargetAfterCard(page([leaving], composer), leaving), composer)
  assert.equal(focusTargetAfterCard(page([], null), leaving), null)
})
