import assert from 'node:assert/strict'
import test from 'node:test'
import {
  CRON_MAXIMUM_DURATION_SECONDS,
  CRON_MAXIMUM_INTERVAL_SECONDS,
  cronAgentRequestIsCurrent,
  cronJobIsActive,
  cronJobStatus,
  cronPromptPreview,
  durationParts,
  durationSeconds,
  formatCronDuration,
  validateCronDuration,
  type CronJob,
} from './cronJobs.ts'

test('duration controls round-trip bounded whole minutes', () => {
  assert.deepEqual(durationParts(2 * 86_400 + 3 * 3_600 + 4 * 60), {
    days: 2,
    hours: 3,
    minutes: 4,
  })
  assert.equal(durationSeconds({ days: 2, hours: 3, minutes: 4 }), 183_840)
  assert.equal(durationSeconds({ days: 0, hours: 24, minutes: 0 }), null)
  assert.equal(validateCronDuration(
    { days: 365, hours: 0, minutes: 0 }, CRON_MAXIMUM_INTERVAL_SECONDS, 'Cadence'), null)
  assert.match(validateCronDuration(
    { days: 30, hours: 0, minutes: 1 }, CRON_MAXIMUM_DURATION_SECONDS, 'Maximum duration')!, /30 days/)
  assert.equal(formatCronDuration(183_840), '2d 3h 4m')
})

test('status exposes one pending occurrence and active state without hidden phase data', () => {
  const job: CronJob = {
    id: 'job', ownerUserId: 'owner', agentId: 'agent', prompt: '  inspect\ncarefully  ',
    intervalSeconds: 60, maxRunDurationSeconds: 60, nextRunAt: '2026-08-30T00:00:00Z',
    isolated: false, oneShot: false, pending: true, revision: 0, createdAt: '2026-08-30T00:00:00Z',
    updatedAt: '2026-08-30T00:00:00Z', providerId: 'provider', providerName: 'Provider',
    selectedModel: 'model', reasoningEffort: null, lastRun: null,
  }
  assert.equal(cronJobStatus(job), 'One run waiting')
  assert.equal(cronJobIsActive(job), false)
  assert.equal(cronPromptPreview(job.prompt), 'inspect carefully')
  assert.equal('scheduleOffsetSeconds' in job, false)

  const cancelling: CronJob = {
    ...job,
    pending: false,
    lastRun: {
      id: 'run', status: 'running', createdAt: job.createdAt,
      startedAt: job.createdAt, completedAt: null, error: null,
      scheduledFor: job.createdAt, cancellationRequestedAt: job.createdAt,
      timedOutAt: null,
    },
  }
  assert.equal(cronJobStatus(cancelling), 'Cancelling')
  assert.equal(cronJobIsActive(cancelling), true)
})

test('cron request completions remain scoped to the agent that started them', () => {
  assert.equal(cronAgentRequestIsCurrent('agent-a', 1, 'agent-a', 1), true)
  assert.equal(cronAgentRequestIsCurrent('agent-a', 1, 'agent-b', 2), false)
  assert.equal(cronAgentRequestIsCurrent('agent-a', 1, null, 2), false)
  assert.equal(cronAgentRequestIsCurrent('agent-a', 1, 'agent-a', 3), false)
})
