import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'

const css = readFileSync(new URL('./styles.css', import.meta.url), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '')

/** Splits at one of `separators` outside brackets. */
function split(source: string, separators: RegExp): string[] {
  const parts = ['']
  let depth = 0
  for (const character of source) {
    if (character === '(' || character === '[') depth += 1
    if (character === ')' || character === ']') depth -= 1
    if (depth === 0 && separators.test(character)) parts.push('')
    else parts[parts.length - 1] += character
  }
  return parts.map(part => part.trim()).filter(Boolean)
}

/** Whether a compound names what it styles by class, id, attribute or as the page's one h1: every arm of an `:is()` must. */
function named(compound: string): boolean {
  const arms = /^:is\((.*)\)$/.exec(compound)
  if (arms) return split(arms[1]!, /,/).every(arm => named(split(arm, /[\s>+~]/).at(-1)!))
  return /[.#[]|^h1$/.test(compound.replace(/:(not|has|is)\((?:[^()]|\([^()]*\))*\)/g, ''))
}

function wideSelectors(source: string): string[] {
  const selectors = [...source.matchAll(/([^{}]+)\{/g)].map(match => match[1]!.trim())
    .filter(prelude => !prelude.startsWith('@')).flatMap(prelude => split(prelude, /,/))
  return selectors.filter(selector => {
    const compounds = split(selector, /[\s>+~]/)
    const last = compounds.pop()!
    return compounds.some(compound => compound.includes(':has(')) && !named(last)
  })
}

// The browser restyles everything the last part of a `:has()` rule can name after any change below the
// rule's first part. With `> *` or `> :not(…)` there, each key in the message box and each piece of a
// streamed answer restyled the whole conversation (2,900 elements), whatever page the rule was for.
test('a rule that depends on :has() names what it styles, so a change restyles only that', () => {
  assert.ok(css.includes(':has('))
  assert.deepEqual(wideSelectors(css), [])
})

test('the check finds the selectors it is for', () => {
  assert.deepEqual(wideSelectors('.a:has(> .b) > * {} .a:has(.b) > :not(.c) {} .a:has(p + p) > :first-child {} .a:has(.b) :is(.c, p) {}').length, 4)
  assert.deepEqual(wideSelectors('.a:has(> .b) > .c {} .a:has(.b) {} td:has(> a)::before {} .a:has(.b) > :is(.c, [for="d"]) {} @media x { .a > * {} }'), [])
})
