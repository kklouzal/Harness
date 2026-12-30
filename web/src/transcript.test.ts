import assert from 'node:assert/strict'
import test from 'node:test'
import { cronResultJobId, harnessNoticeLabel, insertCompactionBoundaries, orderedTranscriptItemsWithReasoning } from './transcript.ts'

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
    orderedTranscriptItemsWithReasoning(messages, tools).map((item) => item.kind === 'message' ? item.message.id : item.kind === 'tool' ? item.tool.id : item.kind),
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
    orderedTranscriptItemsWithReasoning(messages, tools).map((item) => item.kind === 'message' ? item.message.id : item.kind === 'tool' ? item.tool.id : item.kind),
    ['older-tool', 'older-final', 'later-user'],
  )
})

test('falls back to durable timestamps for unrelated runs and unsequenced messages', () => {
  const messages = [
    { id: 'later', runId: null, runSequence: null, createdAt: '2026-01-01T00:00:02Z' },
    { id: 'earlier', runId: null, runSequence: null, createdAt: '2026-01-01T00:00:01Z' },
  ]

  assert.deepEqual(
    orderedTranscriptItemsWithReasoning(messages, []).map((item) => item.kind === 'message' && item.message.id),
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

const itemName = (item: { kind: string; message?: { id: string }; tool?: { id: string }; reasoning?: { id: string }; run?: { id: string } }) =>
  item.message?.id ?? item.tool?.id ?? item.reasoning?.id ?? `${item.kind}:${item.run?.id}`
const permutations = <T,>(values: T[]): T[][] => values.length <= 1 ? [values]
  : values.flatMap((value, index) => permutations([...values.slice(0, index), ...values.slice(index + 1)]).map((rest) => [value, ...rest]))

test('concurrent runs with timestamps that disagree with run sequence have one input-independent order', () => {
  // An isolated occurrence can run beside the main run; persisted text can carry a later
  // sequence but an earlier timestamp than a tool from the same run.
  const at = (second: number) => `2026-01-01T00:00:${String(second).padStart(2, '0')}Z`
  const messages = [
    { id: 'a-user', runId: 'run-a', runSequence: 0, createdAt: at(10) },
    { id: 'a-final', runId: 'run-a', runSequence: 3, createdAt: at(20) },
    { id: 'b-user', runId: 'run-b', runSequence: 0, createdAt: at(25) },
    { id: 'plain', runId: null, runSequence: null, createdAt: at(5) },
  ]
  const tools = [
    { id: 'a-tool', runId: 'run-a', runSequence: 1, requestedAt: at(30) },
    { id: 'b-tool', runId: 'run-b', runSequence: 1, requestedAt: at(26) },
  ]
  const reasoning = [{ id: 'a-reasoning', runId: 'run-a', runSequence: 2, createdAt: at(31) }]
  const failures = [{ id: 'run-b', status: 'failed' as const, createdAt: at(25), completedAt: at(27), error: 'stopped' }]
  const orders = new Set<string>()
  for (const messageOrder of permutations(messages))
    for (const toolOrder of permutations(tools))
      orders.add(orderedTranscriptItemsWithReasoning(messageOrder, toolOrder, reasoning, failures).map(itemName).join(' > '))
  // Each run keeps its sequence; runs interleave by the next durable item's time.
  assert.deepEqual([...orders], ['plain > a-user > b-user > b-tool > failure:run-b > a-tool > a-reasoning > a-final'])
})

test('equal timestamps across runs order message, tool, reasoning, failure, then ID', () => {
  const at = '2026-01-01T00:00:00Z'
  const items = orderedTranscriptItemsWithReasoning(
    [{ id: 'm-2', runId: null, runSequence: null, createdAt: at }, { id: 'm-1', runId: 'run-m', runSequence: 0, createdAt: at }],
    [{ id: 't-1', runId: 'run-t', runSequence: 0, requestedAt: at }],
    [{ id: 'r-1', runId: 'run-r', runSequence: 0, createdAt: at }],
    [{ id: 'run-f', status: 'failed', createdAt: at, completedAt: null, error: 'failed' }],
  )
  assert.deepEqual(items.map(itemName), ['m-1', 'm-2', 't-1', 'r-1', 'failure:run-f'])
})

test('boundaries sharing one anchor stay chronological and follow the last item of their source', () => {
  const at = (second: number) => `2026-01-01T00:00:0${second}Z`
  const items = orderedTranscriptItemsWithReasoning(
    [{ id: 'user', runId: 'run-a', runSequence: 0, createdAt: at(1) },
      { id: 'answer', runId: 'run-a', runSequence: 3, createdAt: at(4) },
      { id: 'next', runId: null, runSequence: null, createdAt: at(5) }],
    [{ id: 'tool', runId: 'run-a', runSequence: 1, providerTurnId: 'turn', requestedAt: at(2) }],
    [{ id: 'thought', runId: 'run-a', runSequence: 2, createdAt: at(3) }],
  )
  const boundary = (id: string, cutoffKind: 'run' | 'provider_turn' | 'ordinary_turn', cutoffSourceId: string, second: number, active = false) =>
    ({ id, cutoffKind, cutoffSourceId, createdAt: at(second), active })
  const result = insertCompactionBoundaries(items, [
    boundary('run-late', 'run', 'run-a', 8),
    boundary('run-early', 'run', 'run-a', 6),
    boundary('turn', 'provider_turn', 'turn', 7),
    boundary('message', 'ordinary_turn', 'next', 9),
    boundary('missing-inactive', 'ordinary_turn', 'unloaded', 1),
    boundary('missing-active', 'ordinary_turn', 'unloaded', 2, true),
  ])
  assert.deepEqual(result.map((item) => item.kind === 'compaction' ? `[${item.compaction.id}]` : itemName(item)), [
    '[missing-active]', 'user', 'tool', '[turn]', 'thought', 'answer', '[run-early]', '[run-late]', 'next', '[message]',
  ])
})

test('a wake turn input written by Harness is a notice, not the user’s message', async () => {
  const { harnessNoticeLabel } = await import('./transcript.ts')
  const opening = (content: string) => ({ role: 'user', runSequence: 0, content })
  const wake = { wake: true }
  // The run says the turn is Harness's own; the header only names the notice.
  assert.equal(harnessNoticeLabel(opening('[Harness timer elapsed]\nWake reason: check the build'), wake), 'Timer elapsed')
  assert.equal(harnessNoticeLabel(opening('[Harness background job completed]\nJob: 1'), wake), 'Background job finished')
  assert.equal(harnessNoticeLabel(opening('[Harness subagent result]\nSubagent: scout'), wake), 'Subagent result')
  assert.equal(harnessNoticeLabel(opening('[Harness team wait] Timed out after 5 min.'), wake), 'Team wait ended')
  assert.equal(harnessNoticeLabel(opening('[Harness run interrupted]\nHarness stopped or restarted before this turn finished.'), wake),
    'Resumed after interruption')
  assert.equal(harnessNoticeLabel(opening('[Harness something this page has never heard of]\nDetails'), wake), 'Harness notice')
  // Events delivered to an idle conversation come as a batch (ConversationWakes.BatchContent), named after the first of them.
  const batch = (...events: string[]) => opening('[Harness events: 2 ready; oldest ready 2026-12-01T09:00:00Z; assembled 2026-12-01T09:00:01Z]\n'
    + 'Events can arrive late while the conversation is busy; none is dropped.\n\n' + events.join('\n\n---\n\n')
    + '\n\nHandle relevant events together; do not merely acknowledge them.')
  assert.equal(harnessNoticeLabel(batch('[Harness task ledger]\nYour turn ended, but these parts can go on.'), wake), 'Task ledger')
  assert.equal(harnessNoticeLabel(batch('[Harness subagent result]\nSubagent: scout1', '[Harness task ledger]\nParts'), wake), 'Subagent result')
  assert.equal(harnessNoticeLabel(batch('Plain text\n\n[Harness task ledger]'), wake), 'Harness notice')
  assert.equal(harnessNoticeLabel(batch('[Harness task ledger]\nParts'), {}), null)
  // A person who types a message that opens with such a header wrote it: their turn is no wake, so it stays theirs
  // (a USER bubble with Edit), as does any other text of theirs.
  for (const run of [{}, { wake: false }, null, undefined]) {
    assert.equal(harnessNoticeLabel(opening('[Harness timer elapsed]\nI typed this myself'), run), null)
    assert.equal(harnessNoticeLabel(opening('Plan a trip'), run), null)
  }
  // Only the opening user message of the wake turn is the notice.
  assert.equal(harnessNoticeLabel({ role: 'assistant', runSequence: 0, content: '[Harness timer elapsed]' }, wake), null)
  assert.equal(harnessNoticeLabel({ role: 'user', runSequence: 3, content: '[Harness timer elapsed]' }, wake), null)
})

test('a scheduled job result is a Harness notice that names its job', () => {
  const content = '[Harness scheduled job result]\nJob ID: 44444444-4444-4444-8444-444444444401\nPrompt: Check the build.\nRan: 2026-11-11 09:00:04 UTC\n\nGreen.'
  // CronDelivery's notice run carries a `wake:cron-result:…` request ID, so the server marks it as a wake.
  assert.equal(harnessNoticeLabel({ role: 'user', runSequence: 0, content }, { wake: true }), 'Scheduled job result')
  assert.equal(harnessNoticeLabel({ role: 'user', runSequence: 0, content }, {}), null, 'the same text typed by a person is theirs')
  assert.equal(cronResultJobId({ role: 'user', runSequence: 0, content }), '44444444-4444-4444-8444-444444444401')
  assert.equal(harnessNoticeLabel({ role: 'user', runSequence: 0, content: '[Harness heartbeat report]\nRan: 2026-11-11 09:00:04 UTC\n\nGreen.' }, { wake: true }), 'Heartbeat report')
  // Only Harness's own turn-opening message: the same text typed later, or by the assistant, is not a notice.
  assert.equal(cronResultJobId({ role: 'user', runSequence: 2, content }), null)
  assert.equal(cronResultJobId({ role: 'assistant', runSequence: 0, content }), null)
  assert.equal(cronResultJobId({ role: 'user', runSequence: 0, content: '[Harness scheduled job result]\nJob ID: not-a-job\n\nGreen.' }), null)
})
