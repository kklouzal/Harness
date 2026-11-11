import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement, type ReactNode } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { prepareTranscript, renderTranscript } from './transcriptView.ts'
import { hasTerminalRunError, terminalRunErrorTitle } from './transcript.ts'

// The production seam: App prepares rows once, then renders only the supplied rows.
const transcriptNodes = (
  messages: Parameters<typeof prepareTranscript>[0], tools: Parameters<typeof prepareTranscript>[1],
  renderMessage: (message: any) => ReactNode, renderToolGroup: (tools: any[]) => ReactNode,
  reasoning: Parameters<typeof prepareTranscript>[2] = [], renderReasoning: (reasoning: any) => ReactNode = () => null,
  failedRuns: Parameters<typeof prepareTranscript>[3] = [], renderFailure: (run: any) => ReactNode = () => null,
  compactions: Parameters<typeof prepareTranscript>[4] = [], renderCompaction: (compaction: any) => ReactNode = () => null,
) => renderTranscript(prepareTranscript(messages, tools, reasoning, failedRuns, compactions),
  renderMessage, renderToolGroup, renderReasoning, renderFailure, renderCompaction)

test('shows terminal cleanup errors without treating healthy or active runs as failures', () => {
  const runs = [
    { id: 'cancelled', status: 'cancelled', error: 'Cleanup unconfirmed; restart required.' },
    { id: 'succeeded', status: 'succeeded', error: 'Cleanup unconfirmed; restart required.' },
    { id: 'failed', status: 'failed', error: null },
    { id: 'healthy', status: 'succeeded', error: null },
    { id: 'stopped', status: 'cancelled', error: null },
    { id: 'active', status: 'running', error: 'Not a terminal diagnostic.' },
  ].map((run) => ({ ...run, createdAt: '2026-01-01T00:00:00Z', completedAt: '2026-01-01T00:00:02Z' }))
  assert.deepEqual(runs.filter(hasTerminalRunError).map((run) => run.id), ['cancelled', 'succeeded', 'failed'])
  // A cancelled run's text (why it stopped, or a cleanup issue) is headed by what happened to the run.
  assert.deepEqual((['failed', 'cancelled', 'succeeded'] as const).map(terminalRunErrorTitle), ['Run failed', 'Run cancelled', 'Run cleanup issue'])
  const html = renderToStaticMarkup(transcriptNodes(
    [], [], () => null, () => null, [], () => null,
    runs.filter(hasTerminalRunError),
    (run) => createElement('article', { 'data-run': run.id, role: 'alert' }, run.error),
  ))
  assert.match(html, /data-run="cancelled"/)
  assert.match(html, /data-run="succeeded"/)
  assert.doesNotMatch(html, /data-run="healthy"|data-run="active"/)
})

test('renders tool bubbles inside chat history at their durable run-sequence position', () => {
  const messages = [
    { id: 'terminal', runId: 'run-a', runSequence: 2, createdAt: '2026-01-01T00:00:01Z', content: 'Done.' },
    { id: 'intro', runId: 'run-a', runSequence: 0, createdAt: '2026-01-01T00:00:03Z', content: 'Checking now.' },
  ]
  const tools = [
    { id: 'tool', runId: 'run-a', runSequence: 1, requestedAt: '2026-01-01T00:00:02Z', command: 'pwd' },
  ]

  const html = renderToStaticMarkup(transcriptNodes(
    messages,
    tools,
    (message) => createElement('article', { 'data-message-id': message.id }, message.content),
    ([tool]) => createElement('article', { className: 'tool-bubble', 'data-tool-id': tool!.id }, tool!.command),
  ))

  assert.match(html, /^<div class="chat-history" data-transcript-history="true" role="log">/)
  assert.ok(html.indexOf('data-message-id="intro"') < html.indexOf('data-tool-id="tool"'))
  assert.ok(html.indexOf('data-tool-id="tool"') < html.indexOf('data-message-id="terminal"'))
  assert.doesNotMatch(html, /tool-activity|Tool activity/i)
})

test('renders durable reasoning at its run-sequence position and collapsed by default', () => {
  const messages = [
    { id: 'request', runId: 'run-a', runSequence: 0, createdAt: '2026-01-01T00:00:00Z', content: 'Solve it.' },
    { id: 'answer', runId: 'run-a', runSequence: 2, createdAt: '2026-01-01T00:00:02Z', content: 'Done.' },
  ]
  const reasoning = [
    { id: 'thought', runId: 'run-a', runSequence: 1, createdAt: '2026-01-01T00:00:01Z', content: 'Work carefully.' },
  ]

  const html = renderToStaticMarkup(transcriptNodes(
    messages,
    [],
    (message) => createElement('article', { 'data-message-id': message.id }, message.content),
    () => null,
    reasoning,
    (item) => createElement(
      'article',
      { className: 'reasoning-bubble', 'data-reasoning-id': item.id },
      createElement('details', null,
        createElement('summary', null, 'Reasoning'),
        createElement('p', null, item.content)),
    ),
  ))

  assert.ok(html.indexOf('data-message-id="request"') < html.indexOf('data-reasoning-id="thought"'))
  assert.ok(html.indexOf('data-reasoning-id="thought"') < html.indexOf('data-message-id="answer"'))
  assert.match(html, /<article class="reasoning-bubble" data-reasoning-id="thought"><details><summary>Reasoning<\/summary>/)
  assert.doesNotMatch(html, /<details open=""/)
})

test('renders a failed run inline after its saved partial output', () => {
  const html = renderToStaticMarkup(transcriptNodes(
    [{ id: 'partial', runId: 'run-a', runSequence: 1, createdAt: '2026-01-01T00:00:01Z', content: 'Partial answer' }],
    [],
    (message) => createElement('article', { 'data-message-id': message.id }, message.content),
    () => null,
    [],
    () => null,
    [{ id: 'run-a', status: 'failed', createdAt: '2026-01-01T00:00:00Z', completedAt: '2026-01-01T00:00:02Z', error: 'Provider timed out' }],
    (run) => createElement('article', { className: 'run-failure', role: 'alert' }, run.error),
  ))

  assert.ok(html.indexOf('data-message-id="partial"') < html.indexOf('class="run-failure"'))
  assert.match(html, /<article class="run-failure" role="alert">Provider timed out<\/article>/)
})

test('renders a compaction boundary after the exact compacted run', () => {
  const html = renderToStaticMarkup(transcriptNodes(
    [
      { id: 'old-user', runId: 'run-old', runSequence: 0, createdAt: '2026-01-01T00:00:00Z' },
      { id: 'old-answer', runId: 'run-old', runSequence: 2, createdAt: '2026-01-01T00:00:02Z' },
      { id: 'new-user', runId: 'run-new', runSequence: 0, createdAt: '2026-01-01T00:00:03Z' },
    ],
    [{ id: 'old-tool', runId: 'run-old', runSequence: 1, requestedAt: '2026-01-01T00:00:01Z' }],
    (message) => createElement('article', { 'data-message-id': message.id }),
    ([tool]) => createElement('article', { 'data-tool-id': tool!.id }),
    [],
    () => null,
    [],
    () => null,
    [{ id: 'compact', cutoffKind: 'run', cutoffSourceId: 'run-old', createdAt: '2026-01-01T00:00:02Z' }],
    (compaction) => createElement('article', { 'data-compaction-id': compaction.id }),
  ))

  assert.ok(html.indexOf('data-message-id="old-answer"') < html.indexOf('data-compaction-id="compact"'))
  assert.ok(html.indexOf('data-compaction-id="compact"') < html.indexOf('data-message-id="new-user"'))
})

test('groups tools from one provider turn without changing timeline position', () => {
  const html = renderToStaticMarkup(transcriptNodes(
    [{ id: 'answer', runId: 'run-a', runSequence: 3, createdAt: '2026-01-01T00:00:03Z' }],
    [
      { id: 'first', runId: 'run-a', runSequence: 1, providerTurnId: 'turn-a', requestedAt: '2026-01-01T00:00:01Z' },
      { id: 'second', runId: 'run-a', runSequence: 2, providerTurnId: 'turn-a', requestedAt: '2026-01-01T00:00:02Z' },
    ],
    (message) => createElement('article', { 'data-message-id': message.id }),
    (tools) => createElement(
      'article',
      { 'data-tool-group': tools[0]!.providerTurnId },
      tools.map((tool) => createElement('span', { 'data-tool-id': tool.id, key: tool.id })),
    ),
  ))

  assert.equal((html.match(/data-tool-group=/g) ?? []).length, 1)
  assert.ok(html.indexOf('data-tool-id="first"') < html.indexOf('data-tool-id="second"'))
  assert.ok(html.indexOf('data-tool-id="second"') < html.indexOf('data-message-id="answer"'))
})

test('goal-only warnings remain visible while the main run is active or successful', async () => {
  const { hasRunDiagnostic } = await import('./transcript.ts')
  const runs = ['running', 'succeeded'].map((status) => ({
    id: status, status, error: null, goalLedgerError: 'Goal provider unavailable.',
    createdAt: '2026-01-01T00:00:00Z', completedAt: null,
  }))
  assert.equal(runs.filter(hasRunDiagnostic).length, 2)
  assert.equal(runs.filter(hasTerminalRunError).length, 0)
  const html = renderToStaticMarkup(transcriptNodes(
    [], [], () => null, () => null, [], () => null, runs.filter(hasRunDiagnostic),
    (run) => createElement('article', { 'data-run': run.id, role: 'alert' }, run.goalLedgerError),
  ))
  assert.match(html, /data-run="running"/)
  assert.match(html, /data-run="succeeded"/)
})

test('a step-limited run shows its stop once it has ended, including a successful summary', async () => {
  const { hasRunDiagnostic, isStepLimitedRun } = await import('./transcript.ts')
  const runs = ['running', 'succeeded', 'failed'].map((status) => ({
    id: status, status, error: status === 'failed' ? 'Final reply requested tools.' : null, stopReason: 'step_limit',
    createdAt: '2026-01-01T00:00:00Z', completedAt: null,
  }))
  // The stop reason is recorded with the final notice; it is not shown before the run ends.
  assert.deepEqual(runs.filter(hasRunDiagnostic).map((run) => run.id), ['succeeded', 'failed'])
  assert.deepEqual(runs.filter(isStepLimitedRun).map((run) => run.id), ['succeeded', 'failed'])
  assert.equal(isStepLimitedRun({ status: 'succeeded', stopReason: null }), false)
  assert.equal(isStepLimitedRun({ status: 'succeeded' }), false)
})

test('a row element is reused while its data objects are unchanged, even after rows are prepared again', () => {
  const at = (second: number) => `2026-01-01T00:00:0${second}Z`
  const message = { id: 'm', runId: null, runSequence: null, createdAt: at(1), content: 'Hello' }
  const toolA = { id: 'a', runId: 'run', runSequence: 1, providerTurnId: 'turn', requestedAt: at(2) }
  const toolB = { id: 'b', runId: 'run', runSequence: 2, providerTurnId: 'turn', requestedAt: at(3) }
  const thought = { id: 't', runId: 'run', runSequence: 0, createdAt: at(1), contentBytes: 4 }
  const elements = new Map()
  let rendered = 0
  const render = (rows: ReturnType<typeof prepareTranscript>) => {
    const tree = renderTranscript(rows,
      (item) => { rendered += 1; return createElement('p', null, item.id) },
      (tools) => { rendered += 1; return createElement('ul', null, tools.length) },
      (item) => { rendered += 1; return createElement('i', null, item.id) },
      () => null, () => null, elements) as { props: { children: { key: string }[] } }
    return tree.props.children
  }
  const first = render(prepareTranscript([message], [toolA, toolB], [thought]))
  assert.equal(rendered, 3)
  // A window move passes a slice of the same rows; preparing again yields new row objects.
  assert.deepEqual(render(prepareTranscript([message], [toolA, toolB], [thought]).slice(1)), first.slice(1))
  assert.equal(rendered, 3)
  // A changed message and a replaced tool in a group render again; unchanged rows do not.
  const second = render(prepareTranscript([{ ...message, content: 'Hello again' }], [toolA, { ...toolB }], [thought]))
  assert.equal(rendered, 5)
  assert.notEqual(second[0], first[0])
  assert.notEqual(second.at(-1), first.at(-1))
  assert.equal(second[1], first[1])
  assert.deepEqual(second.map((element) => element.key), first.map((element) => element.key))
})

test('collapses consecutive rewound rows into one keyed group and keeps visible rows outside it', () => {
  const at = (second: number) => `2026-01-01T00:00:0${second}Z`
  const messages = [
    { id: 'kept', runId: 'run-a', runSequence: 0, createdAt: at(1), content: 'Visible request.' },
    { id: 'hidden-answer', runId: 'run-a', runSequence: 2, createdAt: at(3), content: 'Hidden answer.', rewound: true },
    { id: 'hidden-next', runId: 'run-b', runSequence: 0, createdAt: at(4), content: 'Hidden request.', rewound: true },
    { id: 'after', runId: 'run-c', runSequence: 0, createdAt: at(5), content: 'After the rewind.' },
  ]
  const tools = [{ id: 'hidden-tool', runId: 'run-a', runSequence: 1, requestedAt: at(2), command: 'ls', rewound: true }]
  const rows = prepareTranscript(messages, tools)
  const html = renderToStaticMarkup(renderTranscript(rows,
    (message: any) => createElement('article', { 'data-message-id': message.id }, message.content),
    ([tool]: any[]) => createElement('article', { 'data-tool-id': tool.id }, tool.command),
    undefined, undefined, undefined, undefined,
    (row) => row.kind === 'message' ? (row.message as any).rewound === true
      : row.kind === 'tool-group' && row.tools.every((tool: any) => tool.rewound === true)))
  const group = html.indexOf('<details data-transcript-key="rewound:tool-group:run-a:execution:hidden-tool" class="rewound-history">')
  assert.ok(group > html.indexOf('data-message-id="kept"'))
  assert.match(html, /<summary>Rewound<span>3 items<\/span><\/summary>/)
  assert.ok(html.indexOf('data-tool-id="hidden-tool"') > group)
  assert.ok(html.indexOf('data-message-id="hidden-next"') < html.indexOf('</details>'))
  assert.ok(html.indexOf('data-message-id="after"') > html.indexOf('</details>'))
})

test('a rewound run takes its failure card into the rewound group', async () => {
  const { isRewoundRow, rewoundRunIds } = await import('./transcriptView.ts')
  const rows = [
    { kind: 'message' as const, message: { rewound: true, runId: 'run-1', runSequence: 0 } },
    { kind: 'tool-group' as const, tools: [{ rewound: true }] },
    { kind: 'failure' as const, run: { id: 'run-1' } },
    { kind: 'message' as const, message: { rewound: true, runId: 'run-2', runSequence: 0 } },
    { kind: 'message' as const, message: { runId: 'run-3', runSequence: 0 } },
    { kind: 'failure' as const, run: { id: 'run-3' } },
    // A run kept up to a point keeps its opening message, and so its card.
    { kind: 'message' as const, message: { rewound: true, runId: 'run-3', runSequence: 4 } },
  ]
  const rewound = rewoundRunIds(rows)
  assert.deepEqual([...rewound], ['run-1', 'run-2'])
  assert.deepEqual(rows.map((row) => isRewoundRow(row, rewound)), [true, true, true, true, false, false, true])
})
