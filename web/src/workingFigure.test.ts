import assert from 'node:assert/strict'
import test from 'node:test'
import { FIGURE_COLUMNS, FIGURE_ROWS, figureScenes } from './workingFigure.ts'
import { workingActivity } from './providerTelemetry.ts'

test('every frame of the figure has the same size, in characters that every font has', () => {
  for (const [scene, frames] of Object.entries(figureScenes)) {
    assert.ok(frames.length > 1, scene)
    for (const { text, ms } of frames) {
      const rows = text.split('\n')
      assert.equal(rows.length, FIGURE_ROWS, scene)
      for (const row of rows) assert.match(row, new RegExp(`^[ -~]{${FIGURE_COLUMNS}}$`), scene)
      assert.ok(ms >= 160, 'a few frames per second')
    }
  }
})

const run = (status: 'queued' | 'running') => ({ id: 'run', status })
const idle = { activeRun: null, shownElsewhere: false, thinking: false, callsWritten: 0, toolsRunning: 0, waitsForSubagents: false, providerProgress: null }
const progress = { conversationId: 'chat', runId: 'run', sequence: 1, phase: 'input_processing' as const, totalInputTokens: 100, cachedInputTokens: 0, processedInputTokens: 40,
  elapsedMilliseconds: 0, reset: false }
const scene = (activity: Partial<Parameters<typeof workingActivity>[0]>) => workingActivity({ ...idle, ...activity } as Parameters<typeof workingActivity>[0])?.scene ?? null

test('the figure follows what the run does, the most particular thing first', () => {
  assert.equal(scene({}), null)
  assert.equal(scene({ waitsForSubagents: true }), 'team')
  assert.equal(scene({ activeRun: run('queued'), waitsForSubagents: true }), 'waiting')
  assert.equal(scene({ activeRun: run('running') }), 'waiting')
  assert.equal(scene({ activeRun: run('running'), providerProgress: progress }), 'reading')
  assert.equal(scene({ activeRun: run('running'), providerProgress: { ...progress, runId: 'an earlier run' } }), 'waiting')
  assert.equal(scene({ activeRun: run('running'), thinking: true }), 'thinking')
  assert.equal(scene({ activeRun: run('running'), thinking: true, toolsRunning: 2 }), 'tool')
  assert.equal(scene({ activeRun: run('running'), thinking: true, callsWritten: 1, toolsRunning: 2 }), 'writing')
  assert.equal(scene({ activeRun: run('running'), thinking: true, shownElsewhere: true }), null)
  assert.equal(scene({ waitsForSubagents: true, shownElsewhere: true }), null)
})
