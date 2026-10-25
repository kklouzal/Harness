import assert from 'node:assert/strict'
import test from 'node:test'
import {
  CRON_MAXIMUM_DURATION_SECONDS,
  CRON_MAXIMUM_INTERVAL_SECONDS,
  acknowledgedCronJobPath,
  cronAgentRequestIsCurrent,
  cronJobIsActive,
  cronJobStatus,
  cronPromptPreview,
  decodeCronJob,
  decodeCronJobs,
  durationParts,
  durationSeconds,
  formatCronDuration,
  mergeCronJobSnapshot,
  validateCronDuration,
  type CronJob,
} from './cronJobs.ts'

test('duration controls round-trip bounded whole minutes', () => {
  assert.deepEqual(durationParts(2 * 86_400 + 3 * 3_600 + 4 * 60), {
    days: 2,
    hours: 3,
    minutes: 4,
    seconds: 0,
  })
  assert.equal(durationSeconds({ days: 2, hours: 3, minutes: 4, seconds: 0 }), 183_840)
  assert.equal(durationSeconds({ days: 0, hours: 24, minutes: 0, seconds: 0 }), null)
  assert.equal(validateCronDuration(
    { days: 365, hours: 0, minutes: 0, seconds: 0 }, CRON_MAXIMUM_INTERVAL_SECONDS, 'Cadence'), null)
  assert.match(validateCronDuration(
    { days: 30, hours: 0, minutes: 1, seconds: 0 }, CRON_MAXIMUM_DURATION_SECONDS, 'Maximum duration')!, /30 days/)
  assert.equal(formatCronDuration(183_840), '2d 3h 4m')
})

test('editing and displaying schedules preserves API-supported second precision', () => {
  for (const total of [60, 61, 119, 3_601, 86_399, CRON_MAXIMUM_INTERVAL_SECONDS]) {
    assert.equal(durationSeconds(durationParts(total)), total)
  }
  assert.equal(formatCronDuration(61), '1m 1s')
  assert.equal(durationSeconds({ days: 0, hours: 0, minutes: 1, seconds: 60 }), null)
  assert.equal(durationSeconds({ days: Number.MAX_SAFE_INTEGER, hours: 0, minutes: 0, seconds: 0 }), null)
  assert.match(validateCronDuration(durationParts(59), CRON_MAXIMUM_INTERVAL_SECONDS, 'Cadence')!, /1 minute/)
  assert.match(validateCronDuration(durationParts(CRON_MAXIMUM_DURATION_SECONDS + 1),
    CRON_MAXIMUM_DURATION_SECONDS, 'Maximum duration')!, /30 days/)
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

const wireJob = (overrides: Record<string, unknown> = {}) => ({
  id: 'job-a', ownerUserId: 'user-a', agentId: 'agent-a', prompt: 'Check the system.',
  intervalSeconds: 3600, maxRunDurationSeconds: 600, isolated: false, oneShot: false,
  nextRunAt: '2026-10-25T13:00:00Z', pending: false, revision: 7,
  createdAt: '2026-10-25T12:00:00Z', updatedAt: '2026-10-25T12:00:00Z',
  providerId: 'provider-a', providerName: 'Provider A', selectedModel: 'model-a', reasoningEffort: null,
  lastRun: null, ...overrides,
})

test('cron DTO admission validates the full owned row, nullable run, identity and exact write revision', () => {
  assert.deepEqual(decodeCronJob(wireJob(), 'agent-a', 'job-a', 7), wireJob())
  const lastRun = { id: 'run-a', status: 'running', createdAt: '2026-10-25T12:00:00Z', scheduledFor: '2026-10-25T12:00:00Z',
    startedAt: '2026-10-25T12:00:00Z', completedAt: null, cancellationRequestedAt: null, timedOutAt: null, error: null }
  assert.deepEqual(decodeCronJob(wireJob({ lastRun }), 'agent-a').lastRun, lastRun)
  for (const invalid of [null, {}, wireJob({ agentId: 'another-agent' }), wireJob({ id: 'another-job' }),
    wireJob({ revision: 6 }), wireJob({ revision: 8 }), wireJob({ revision: Number.MAX_SAFE_INTEGER + 1 }), wireJob({ prompt: ' ' }),
    wireJob({ prompt: 'x'.repeat(20_001) }), wireJob({ intervalSeconds: 59 }), wireJob({ maxRunDurationSeconds: Infinity }),
    wireJob({ isolated: null }), wireJob({ pending: undefined }), wireJob({ nextRunAt: 'not-a-date' }),
    wireJob({ providerId: null }), wireJob({ selectedModel: '' }), wireJob({ reasoningEffort: 1 }),
    wireJob({ lastRun: undefined }), wireJob({ lastRun: { ...lastRun, status: {} } }),
    wireJob({ lastRun: { ...lastRun, completedAt: 1 } })])
    assert.throws(() => decodeCronJob(invalid, 'agent-a', 'job-a', 7), /Scheduled job/)
})

test('canonical Cron cache snapshots retain newer observed data without changing editor authority', () => {
  const current = decodeCronJob(wireJob({ revision: 5, prompt: 'External revision' }), 'agent-a')
  const delayed = decodeCronJob(wireJob({ revision: 4, prompt: 'Older own revision' }), 'agent-a')
  assert.deepEqual(mergeCronJobSnapshot([current], [delayed]), [current])
  assert.deepEqual(mergeCronJobSnapshot([delayed], [current]), [current])
  assert.deepEqual(mergeCronJobSnapshot([current], []), [])
})

test('cron lists reject malformed rows, duplicate IDs and foreign-agent rows before publishing', () => {
  assert.deepEqual(decodeCronJobs([], 'agent-a'), [])
  assert.deepEqual(decodeCronJobs([wireJob()], 'agent-a'), [wireJob()])
  for (const invalid of [{}, [{}], [wireJob(), wireJob()], [wireJob({ agentId: 'another-agent' })]])
    assert.throws(() => decodeCronJobs(invalid, 'agent-a'), /Scheduled job/)
})

test('cron acknowledgement locations admit only exact relative owned UUID resources', () => {
  const path = '/api/cron-jobs/10000000-0000-4000-8000-0000000000ab'
  assert.equal(acknowledgedCronJobPath(path), path)
  assert.equal(acknowledgedCronJobPath(path.toUpperCase()), path)
  for (const invalid of [null, '', '/api/cron-jobs/job-a', `${path}?edit=true`, `${path}#fragment`, `${path}/`,
    `https://external.example${path}`, `//external.example${path}`, path.replace('/cron-jobs/', '/providers/'), `${path}/../other`])
    assert.equal(acknowledgedCronJobPath(invalid), null)
})
