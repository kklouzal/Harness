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

test('a summary stands where it happened, between the rows before and after it, not where the text it covers ends', () => {
  const at = (second: number) => `2026-01-01T00:00:0${second}Z`
  const items = orderedTranscriptItemsWithReasoning(
    [{ id: 'user', runId: 'run-a', runSequence: 0, createdAt: at(1) },
      { id: 'answer', runId: 'run-a', runSequence: 3, createdAt: at(5) },
      { id: 'next', runId: 'run-b', runSequence: 0, createdAt: at(7) }],
    [{ id: 'tool', runId: 'run-a', runSequence: 1, providerTurnId: 'turn', requestedAt: at(2) }],
    [{ id: 'thought', runId: 'run-a', runSequence: 2, createdAt: at(4) }],
  )
  const names = (compactions: { id: string; createdAt: string }[], complete?: boolean) =>
    insertCompactionBoundaries(items, compactions, complete).map((item) => item.kind === 'compaction' ? `[${item.compaction.id}]` : itemName(item))
  // During a run, between runs, two in a row, after everything; the order they are given in does not matter.
  assert.deepEqual(names([{ id: 'later', createdAt: at(8) }, { id: 'between-2', createdAt: at(6) }, { id: 'in-run', createdAt: at(3) },
    { id: 'between-1', createdAt: at(6) }]),
  ['user', 'tool', '[in-run]', 'thought', 'answer', '[between-1]', '[between-2]', 'next', '[later]'])
  // One from before every held row belongs to history that is not loaded yet, unless the view holds it all.
  assert.deepEqual(names([{ id: 'older', createdAt: at(0) }], false), ['user', 'tool', 'thought', 'answer', 'next'])
  assert.deepEqual(names([{ id: 'older', createdAt: at(0) }]), ['[older]', 'user', 'tool', 'thought', 'answer', 'next'])
  assert.deepEqual(insertCompactionBoundaries([], [{ id: 'only', createdAt: at(0) }], false), [])
  // Timestamps with microseconds and trimmed zeros.
  assert.deepEqual(names([{ id: 'exact', createdAt: '2026-01-01T00:00:01.000001Z' }]).slice(0, 3), ['user', '[exact]', 'tool'])
})

test('a message that reached the agent during its run stands behind the work it followed', () => {
  const at = '2026-01-01T00:00:00Z'
  const delivered = (id: string, runSequence: number, offset: number) =>
    ({ id, runId: 'run', runSequence, createdAt: at, role: 'user', content: id, delivered: { origin: 'user_steering' as const, offset } })
  const items = orderedTranscriptItemsWithReasoning(
    [delivered('second', 2, 40), { id: 'user', runId: 'run', runSequence: 0, createdAt: at }, delivered('later', 4, 60), delivered('first', 2, 20),
      { id: 'final', runId: 'run', runSequence: 5, createdAt: at }, delivered('early', 0, 10)],
    [{ id: 'one', runId: 'run', runSequence: 1, requestedAt: at }, { id: 'two', runId: 'run', runSequence: 2, requestedAt: at },
      { id: 'three', runId: 'run', runSequence: 4, requestedAt: at }],
    [{ id: 'thought', runId: 'run', runSequence: 3, createdAt: at }],
  )
  assert.deepEqual(items.map(itemName), ['user', 'early', 'one', 'two', 'first', 'second', 'thought', 'three', 'later', 'final'])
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
  assert.equal(harnessNoticeLabel(batch('[Harness task ledger]\nYour turn ended, but these parts can go on.'), wake), 'Task Ledger')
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
