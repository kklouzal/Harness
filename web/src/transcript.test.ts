import assert from 'node:assert/strict'
import test from 'node:test'
import { insertCompactionBoundaries, orderedTranscriptItems, orderedTranscriptItemsWithReasoning } from './transcript.ts'

test('orders durable reasoning independently in its run sequence', () => {
  const items = orderedTranscriptItemsWithReasoning(
    [{ id: 'answer', runId: 'run-a', runSequence: 3, createdAt: '2026-01-01T00:00:01Z' }],
    [{ id: 'tool', runId: 'run-a', runSequence: 2, requestedAt: '2026-01-01T00:00:02Z' }],
    [{ id: 'reasoning', runId: 'run-a', runSequence: 1, createdAt: '2026-01-01T00:00:03Z' }],
  )
  assert.deepEqual(items.map((item) => item.kind), ['reasoning', 'tool', 'message'])
})

test('places a failed-run item after its last durable item and before a later run', () => {
  const items = orderedTranscriptItemsWithReasoning(
    [
      { id: 'partial', runId: 'run-a', runSequence: 3, createdAt: '2026-01-01T00:00:03Z' },
      { id: 'next', runId: 'run-b', runSequence: 0, createdAt: '2026-01-01T00:00:05Z' },
    ],
    [{ id: 'tool', runId: 'run-a', runSequence: 1, requestedAt: '2026-01-01T00:00:01Z' }],
    [{ id: 'reasoning', runId: 'run-a', runSequence: 2, createdAt: '2026-01-01T00:00:02Z' }],
    [{ id: 'run-a', status: 'failed', createdAt: '2026-01-01T00:00:00Z', completedAt: '2026-01-01T00:00:04Z', error: 'timed out' }],
  )

  assert.deepEqual(items.map((item) => item.kind), ['tool', 'reasoning', 'message', 'failure', 'message'])
})

test('orders mixed assistant text and tool executions by durable run sequence', () => {
  const messages = [
    { id: 'final', runId: 'run-a', runSequence: 4, createdAt: '2026-01-01T00:00:01Z' },
    { id: 'intro', runId: 'run-a', runSequence: 0, createdAt: '2026-01-01T00:00:04Z' },
  ]
  const tools = [
    { id: 'second-tool', runId: 'run-a', runSequence: 3, requestedAt: '2026-01-01T00:00:02Z' },
    { id: 'first-tool', runId: 'run-a', runSequence: 1, requestedAt: '2026-01-01T00:00:03Z' },
  ]

  assert.deepEqual(
    orderedTranscriptItems(messages, tools).map((item) => item.kind === 'message' ? item.message.id : item.tool.id),
    ['intro', 'first-tool', 'second-tool', 'final'],
  )
})

test('preserves tool bubbles from an older run after a later run is present', () => {
  const messages = [
    { id: 'older-final', runId: 'run-a', runSequence: 2, createdAt: '2026-01-01T00:00:02Z' },
    { id: 'later-user', runId: 'run-b', runSequence: 0, createdAt: '2026-01-01T00:00:03Z' },
  ]
  const tools = [
    { id: 'older-tool', runId: 'run-a', runSequence: 1, requestedAt: '2026-01-01T00:00:01Z' },
  ]

  assert.deepEqual(
    orderedTranscriptItems(messages, tools).map((item) => item.kind === 'message' ? item.message.id : item.tool.id),
    ['older-tool', 'older-final', 'later-user'],
  )
})

test('falls back to durable timestamps for unrelated runs and unsequenced messages', () => {
  const messages = [
    { id: 'later', runId: null, runSequence: null, createdAt: '2026-01-01T00:00:02Z' },
    { id: 'earlier', runId: null, runSequence: null, createdAt: '2026-01-01T00:00:01Z' },
  ]

  assert.deepEqual(
    orderedTranscriptItems(messages, []).map((item) => item.kind === 'message' && item.message.id),
    ['earlier', 'later'],
  )
})

test('inserts ordinary-turn and run compaction boundaries without disturbing durable order', () => {
  const items = orderedTranscriptItemsWithReasoning(
    [
      { id: 'ordinary', runId: null, runSequence: null, createdAt: '2026-01-01T00:00:00Z' },
      { id: 'run-user', runId: 'run-a', runSequence: 0, createdAt: '2026-01-01T00:00:01Z' },
      { id: 'later', runId: 'run-b', runSequence: 0, createdAt: '2026-01-01T00:00:03Z' },
    ],
    [{ id: 'run-tool', runId: 'run-a', runSequence: 1, requestedAt: '2026-01-01T00:00:02Z' }],
    [],
  )
  const withBoundaries = insertCompactionBoundaries(items, [
    { id: 'ordinary-cut', cutoffKind: 'ordinary_turn' as const, cutoffSourceId: 'ordinary', createdAt: '2026-01-01T00:00:00Z' },
    { id: 'run-cut', cutoffKind: 'run' as const, cutoffSourceId: 'run-a', createdAt: '2026-01-01T00:00:02Z' },
  ])
  assert.deepEqual(withBoundaries.map((item) => item.kind === 'message'
    ? item.message.id
    : item.kind === 'tool' ? item.tool.id
      : item.kind === 'compaction' ? item.compaction.id : item.kind), [
    'ordinary', 'ordinary-cut', 'run-user', 'run-tool', 'run-cut', 'later',
  ])
})

test('places the active boundary before a bounded history whose cutoff is not loaded', () => {
  const items = orderedTranscriptItemsWithReasoning(
    [{ id: 'visible', runId: null, runSequence: null, createdAt: '2026-01-01T00:00:02Z' }],
    [],
    [],
  )

  const withBoundary = insertCompactionBoundaries(items, [
    {
      id: 'active-cut',
      cutoffKind: 'ordinary_turn' as const,
      cutoffSourceId: 'older-not-loaded',
      createdAt: '2026-01-01T00:00:01Z',
      active: true,
    },
    {
      id: 'historical-cut',
      cutoffKind: 'ordinary_turn' as const,
      cutoffSourceId: 'also-not-loaded',
      createdAt: '2025-12-31T00:00:00Z',
      active: false,
    },
  ])

  assert.deepEqual(withBoundary.map((item) => item.kind === 'message'
    ? item.message.id
    : item.kind === 'compaction' ? item.compaction.id : item.kind), [
    'active-cut', 'visible',
  ])
})


test('anchors intra-run compactions after every sibling tool and before subsequent iterations', () => {
  const at = '2026-01-01T00:00:00Z'
  const items = orderedTranscriptItemsWithReasoning(
    [{ id: 'user', runId: 'run', runSequence: 0, createdAt: at },
      { id: 'final', runId: 'run', runSequence: 5, createdAt: at }],
    [{ id: 'first', runId: 'run', runSequence: 1, providerTurnId: 'turn-one', requestedAt: at },
      { id: 'sibling', runId: 'run', runSequence: 2, providerTurnId: 'turn-one', requestedAt: at },
      { id: 'next', runId: 'run', runSequence: 4, providerTurnId: 'turn-two', requestedAt: at }],
    [{ id: 'reasoning', runId: 'run', runSequence: 3, createdAt: at }],
  )
  const withBoundaries = insertCompactionBoundaries(items, [
    { id: 'first-cut', cutoffKind: 'provider_turn', cutoffSourceId: 'turn-one', createdAt: at },
    { id: 'second-cut', cutoffKind: 'provider_turn', cutoffSourceId: 'turn-two', createdAt: at },
  ])
  assert.deepEqual(withBoundaries.map((item) => item.kind === 'message' ? item.message.id
    : item.kind === 'tool' ? item.tool.id : item.kind === 'compaction' ? item.compaction.id : item.kind),
  ['user', 'first', 'sibling', 'first-cut', 'reasoning', 'next', 'second-cut', 'final'])
})
