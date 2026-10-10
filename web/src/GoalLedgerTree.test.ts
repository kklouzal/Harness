import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { GoalLedgerTree } from './GoalLedgerTree.ts'

test('renders stable goal hierarchy, independent support review, and bounded view notice', () => {
  const html = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    version: 3, scopeId: 'scope', focus: 'Complete review', primaryGoalId: 'child', omittedGoalCount: 12,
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
  assert.match(html, /12 additional goals/)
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
  assert.match(html, /d4 dependency/)
  assert.match(html, /related goal: g1, outside this view/)
  assert.match(html, /constraints outside this view are not shown/)
  assert.match(html, /Supporting evidence needs review/)
  assert.match(html, /Additional goals are available in goal history/)
  assert.doesNotMatch(html, /1 additional goals/)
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

test('a single omitted goal is singular and inline labels stay separate words', () => {
  const html = renderToStaticMarkup(createElement(GoalLedgerTree, { ledger: {
    version: 3, scopeId: 'scope', focus: 'Review', primaryGoalId: 'goal', omittedGoalCount: 1,
    goals: [{ id: 'goal', outcome: 'Ship', state: 'active',
      details: [{ id: 'detail', detailRef: 'd1', kind: 'acceptance', text: 'Check evidence' }] }],
  } }))
  assert.match(html, /1 additional goal is outside this working view\./)
  assert.doesNotMatch(html, /1 additional goals/)
  assert.match(html, /<span>d1 acceptance<\/span> Check evidence/)
  assert.match(html, /active<\/span> <strong>Ship<\/strong> <small>Current focus<\/small>/)
})
