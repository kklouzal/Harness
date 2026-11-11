import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { GoalLedgerTree } from './GoalLedgerTree.ts'

test('renders stable goal hierarchy and independent support review', () => {
  const html = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    version: 3, scopeId: 'scope', focus: 'Complete review', primaryGoalId: 'child',
    goals: [
      { id: 'child', parentId: 'parent', outcome: 'Verify behavior', state: 'satisfied', supportPending: true,
        details: [{ id: 'detail', kind: 'acceptance', text: 'Check <escaped> evidence' }] },
      { id: 'parent', outcome: 'Ship change', state: 'active', details: [] },
    ],
  } }))
  assert.match(html, /data-goal-id="parent"><details open=""/)
  assert.ok(html.indexOf('data-goal-id="parent"') < html.indexOf('data-goal-id="child"'))
  assert.match(html, /goal-state satisfied/)
  assert.match(html, /Supporting evidence changed; this goal needs review/)
  assert.match(html, /Current focus/)
  assert.match(html, /Check &lt;escaped&gt; evidence/)
})

test('empty persistent ledgers and legacy flat goals remain usable', () => {
  const empty = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    version: 3, scopeId: 'scope', focus: 'No active task', goals: [],
  } }))
  assert.match(empty, /No goals recorded/)
  const legacy = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    focus: 'Original task', goals: [{ outcome: 'Old goal', state: 'paused', details: [] }],
  } }))
  assert.match(legacy, /Old goal/)
  assert.doesNotMatch(legacy, /<details/)
})

test('renders relationship references and history availability without inventing a count', () => {
  const html = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    version: 3, scopeId: 'scope', focus: 'Review', historyAvailable: true,
    goals: [{ id: 'child', goalRef: 'g2', parentRef: 'g1', parentId: 'parent',
      constraintRefs: ['d3'], outcome: 'Verify', state: 'active',
      details: [{ id: 'detail', detailRef: 'd4', kind: 'dependency', text: 'Review first', relatedGoalRef: 'g1', supportPending: true }] }],
  } }))
  assert.match(html, /g2: Verify/)
  assert.match(html, /Parent g1 is outside/)
  assert.match(html, /Bound constraints: d3/)
  assert.match(html, /<span class="goal-ref">d4<\/span> <span>dependency<\/span> Review first/)
  assert.match(html, /constraints outside this working view are not shown/)
  // A real space separates the detail from its notice (they are inline siblings).
  assert.match(html, /\(related goal: g1, outside this working view\) <small class="goal-support-review">Supporting evidence needs review\.<\/small>/)
  assert.match(html, /Additional goals are available in goal history/)
})

test('working view explains compact closed goals while history pages do not', () => {
  const ledger = {
    version: 3, scopeId: 'scope', focus: 'Release',
    goals: [
      { id: 'done', goalRef: 'g1', outcome: 'Ship parser fix', state: 'satisfied', details: [] },
      { id: 'open', goalRef: 'g2', outcome: 'Release', state: 'active',
        details: [{ id: 'detail', detailRef: 'd3', kind: 'progress', text: 'Build is green' }] },
    ],
  }
  const working = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger }))
  assert.match(working, /Satisfied and cancelled goals show their outcome only; Browse all goals lists their recorded details/)
  const history = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger, showFocus: false }))
  assert.doesNotMatch(history, /show their outcome only/)
  const open = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: { ...ledger, goals: [ledger.goals[1]!] } }))
  assert.doesNotMatch(open, /show their outcome only/)
})

test('inline labels stay separate words', () => {
  const html = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    version: 3, scopeId: 'scope', focus: 'Review', primaryGoalId: 'goal',
    goals: [{ id: 'goal', outcome: 'Ship', state: 'active',
      details: [{ id: 'detail', detailRef: 'd1', kind: 'acceptance', text: 'Check evidence' }] }],
  } }))
  assert.match(html, /<span class="goal-ref">d1<\/span> <span>acceptance<\/span> Check evidence/)
  assert.match(html, /active<\/span> <strong>Ship<\/strong> <small>Current focus<\/small>/)
})

test('a page of saved goals says other goals are on another page and names an empty filter', () => {
  const page = renderToStaticMarkup(createElement(GoalLedgerTree, { showFocus: false, ledger: { focus: 'Saved goal history',
    goals: [{ id: 'child', goalRef: 'g2', parentRef: 'g1', parentId: 'parent', constraintRefs: ['d3'], outcome: 'Verify', state: 'active',
      details: [{ id: 'detail', detailRef: 'd4', kind: 'dependency', text: 'Review first', relatedGoalRef: 'g1' }] }] } }))
  assert.match(page, /Parent g1 is not on this page\./)
  assert.match(page, /\(constraints not on this page are not shown\)/)
  assert.match(page, /related goal: g1, not on this page/)
  assert.doesNotMatch(page, /working view/)
  const empty = renderToStaticMarkup(createElement(GoalLedgerTree, { showFocus: false, emptyText: 'No paused goals.',
    ledger: { focus: 'Saved goal history', goals: [] } }))
  assert.match(empty, /<p>No paused goals\.<\/p>/)
})

test('the focus sentence shows once: not when it only repeats the goal marked as the current focus', () => {
  const goals = [{ id: 'a', outcome: 'Ship the release', state: 'active' as const, details: [] }, { id: 'b', outcome: 'Write notes', state: 'paused' as const, details: [] }]
  const render = (focus: string, primaryGoalId?: string) => renderToStaticMarkup(createElement(GoalLedgerTree, {
    ledger: { version: 3, scopeId: 'scope', focus, goals, ...(primaryGoalId ? { primaryGoalId } : {}) } }))
  const count = (html: string) => html.split('Current focus').length - 1
  // The observer repeated the goal's outcome (case and outer spaces aside): only the marker on the goal remains.
  const same = render(' ship the release ', 'a')
  assert.equal(count(same), 1)
  assert.match(same, /<strong>Ship the release<\/strong> <small>Current focus<\/small>/)
  // A sentence that says more is kept, as its own words after the label.
  const more = render('Ship the release, then write the notes', 'a')
  assert.equal(count(more), 2)
  assert.match(more, /<p><strong>Current focus<\/strong> Ship the release, then write the notes<\/p>/)
  // No goal is marked (none recorded as primary, or it is outside the working view): the sentence is the only statement.
  assert.equal(count(render('Ship the release')), 1)
  assert.match(render('Ship the release', 'elsewhere'), /<p><strong>Current focus<\/strong> Ship the release<\/p>/)
})
