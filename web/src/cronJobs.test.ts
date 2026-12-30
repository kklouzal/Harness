import assert from 'node:assert/strict'
import test from 'node:test'
import {
  CRON_MAXIMUM_DURATION_SECONDS,
  CRON_MAXIMUM_INTERVAL_SECONDS,
  acknowledgedCronJobPath,
  cronAgentRequestIsCurrent,
  cronCadenceText,
  cronChannelLabel,
  cronDaysText,
  cronDeliveryText,
  cronDestinationText,
  cronJobIsActive,
  cronJobIsSettling,
  cronJobStatus,
  cronNextRunText,
  cronPromptPreview,
  cronScheduleSummary,
  decodeCronDeliveryChannels,
  decodeCronJob,
  decodeCronJobs,
  decodeCronRuns,
  durationParts,
  durationSeconds,
  formatCronDuration,
  formatCronTime,
  formatCronTimeWithInstance,
  localDateTimeInputValue,
  mergeCronJobSnapshot,
  validateCronDuration,
  validateCronNextRun,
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

test('a heartbeat is told from a job, with its active hours, and off instead of paused', () => {
  const wire = wireJob({ kind: 'heartbeat', isolated: true, intervalSeconds: 1_800, activeFrom: '08:00', activeUntil: '22:00', activeDays: 31, pausedByFailures: false })
  const heartbeat = decodeCronJob(wire, 'agent-a')
  assert.deepEqual(heartbeat, wire)
  assert.match(cronCadenceText(heartbeat), /^Every 30m, Weekdays, 8:00.AM to 10:00.PM$/)
  assert.equal(cronCadenceText({ ...heartbeat, activeFrom: null, activeUntil: null, activeDays: null }), 'Every 30m')
  assert.doesNotMatch(cronScheduleSummary(heartbeat, () => 'soon'), /isolated/)
  const off = { ...heartbeat, pausedAt: '2026-10-25T13:00:00Z' }
  assert.equal(cronJobStatus(off), 'Off')
  assert.equal(cronJobStatus({ ...off, pausedByFailures: true }), 'Off after five failures')
  assert.equal(cronNextRunText(off), 'Off: no beats run')
  for (const invalid of [{ kind: 'other' }, { activeFrom: '08:00' }, { activeFrom: '8', activeUntil: '9' }, { activeDays: 0 }, { pausedByFailures: 1 }])
    assert.throws(() => decodeCronJob(wireJob(invalid), 'agent-a'), /Scheduled job/)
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

const scheduled: CronJob = {
  id: 'job', ownerUserId: 'owner', agentId: 'agent', prompt: 'inspect', intervalSeconds: 86_400, maxRunDurationSeconds: 60,
  nextRunAt: '2026-11-11T16:00:00Z', isolated: false, oneShot: false, pending: false, revision: 0, createdAt: '2026-08-30T00:00:00Z',
  updatedAt: '2026-08-30T00:00:00Z', providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null, lastRun: null,
}
const ended = { id: 'run', status: 'succeeded' as const, createdAt: scheduled.createdAt, startedAt: scheduled.createdAt, completedAt: scheduled.createdAt,
  error: null, scheduledFor: scheduled.createdAt, cancellationRequestedAt: null, timedOutAt: null }

test('schedule times name their time zone, so the viewer\'s zone and the server\'s cannot be confused', () => {
  assert.equal(formatCronTime('2026-11-11T16:00:00Z', 'en-US', 'America/Phoenix'), 'Nov 11, 2026, 9:00 AM MST')
  assert.equal(formatCronTime('2026-07-01T16:00:00Z', 'en-US', 'Europe/London'), 'Jul 1, 2026, 5:00 PM GMT+1')
  assert.equal(formatCronTime('2026-11-11T16:00:00Z', 'en-US', 'UTC'), 'Nov 11, 2026, 4:00 PM UTC')
})

test('the next run is stated only when one will happen', () => {
  const format = (value: string) => `<${value}>`
  assert.equal(cronNextRunText(scheduled, format), 'Next run <2026-11-11T16:00:00Z>')
  assert.equal(cronNextRunText({ ...scheduled, pending: true }, format), 'Next run <2026-11-11T16:00:00Z> · one occurrence waiting')
  // A one-shot's stored next run moves on when its occurrence is admitted; it never runs again.
  assert.equal(cronNextRunText({ ...scheduled, oneShot: true, oneShotAdmitted: true, lastRun: ended }, format),
    'No further runs: a one-shot job is removed 3 days after it finishes')
  assert.equal(cronNextRunText({ ...scheduled, held: 'provider' }, format),
    'On hold until its provider is available · scheduled <2026-11-11T16:00:00Z>')
})

test('a job whose provider cannot serve it is on hold, and that is not polled as work about to start', () => {
  assert.equal(cronJobStatus({ ...scheduled, held: 'provider', lastRun: ended }), 'On hold: provider unavailable')
  assert.equal(cronJobStatus({ ...scheduled, held: 'provider', pending: true }), 'On hold: provider unavailable')
  assert.equal(cronJobStatus({ ...scheduled, held: 'provider', oneShotAdmitted: true, lastRun: ended }), 'Last run succeeded')
  assert.equal(cronJobStatus({ ...scheduled, held: 'provider', lastRun: { ...ended, status: 'running', completedAt: null } }), 'Running')
  assert.equal(cronJobIsSettling({ ...scheduled, pending: true }), true)
  assert.equal(cronJobIsSettling({ ...scheduled, pending: true, held: 'provider' }), false)
  assert.equal(cronJobIsSettling({ ...scheduled, lastRun: { ...ended, status: 'queued', completedAt: null } }), true)
  assert.equal(cronJobIsSettling(scheduled), false)
})

test('a list row gives cadence, next run and context mode', () => {
  const next = () => 'Nov 11, 9:00 AM'
  assert.equal(cronScheduleSummary(scheduled, next), 'Every day · next Nov 11, 9:00 AM · continuous')
  assert.equal(cronScheduleSummary({ ...scheduled, isolated: true, oneShot: true }, next), 'One-shot · next Nov 11, 9:00 AM · isolated')
  assert.equal(cronScheduleSummary({ ...scheduled, oneShot: true, oneShotAdmitted: true }, next), 'One-shot · no further runs · continuous')
  assert.equal(cronScheduleSummary({ ...scheduled, held: 'provider' }, next), 'Every day · continuous')
  assert.equal(cronScheduleSummary({ ...scheduled, lastRun: { ...ended, status: 'running', completedAt: null } }, next), 'Every day · continuous')
})

test('the next-run field is a local time that must be a future instant within the longest cadence', () => {
  const now = Date.parse('2026-11-10T12:00:00Z')
  assert.deepEqual(validateCronNextRun('', now), { instant: null, error: null })
  assert.equal(validateCronNextRun('not a time', now).error, 'Next run must be a date and time.')
  const local = (offsetMs: number) => localDateTimeInputValue(new Date(now + offsetMs))
  assert.equal(validateCronNextRun(local(-60_000), now).error, 'Next run must be in the future.')
  assert.equal(validateCronNextRun(local(366 * 86_400_000), now).error, 'Next run must be within 365 days.')
  // The field has minute precision; its value names the same minute as the instant sent.
  const accepted = validateCronNextRun(local(90 * 60_000), now)
  assert.equal(accepted.error, null)
  assert.equal(accepted.instant, new Date(now + 90 * 60_000).toISOString())
  assert.equal(localDateTimeInputValue(accepted.instant!), local(90 * 60_000))
  assert.match(local(0), /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/)
})

test('the job decoder accepts the run-history fields and refuses malformed ones', () => {
  const wire = { ...scheduled, id: 'job', agentId: 'agent', conversationId: '44444444-4444-4444-8444-444444444401', held: 'provider', oneShotAdmitted: true }
  assert.equal(decodeCronJob(wire, 'agent').held, 'provider')
  // A server that does not send them yet still decodes.
  assert.equal(decodeCronJob({ ...scheduled }, 'agent').conversationId, undefined)
  for (const bad of [{ conversationId: 'not-a-uuid' }, { held: 'quota' }, { oneShotAdmitted: 'yes' }])
    assert.throws(() => decodeCronJob({ ...wire, ...bad }, 'agent'), /invalid/)
})

test('a viewer in another zone than the instance also sees the time the agent reads', () => {
  const at = '2026-11-11T16:00:00Z'
  assert.equal(formatCronTimeWithInstance(at, 'America/Phoenix', 'en-US', 'Europe/Berlin'), 'Nov 11, 2026, 5:00 PM GMT+1 (9:00 AM MST for the agent)')
  // Another calendar day there is said in full.
  assert.equal(formatCronTimeWithInstance('2026-11-11T02:00:00Z', 'America/Phoenix', 'en-US', 'Europe/Berlin'),
    'Nov 11, 2026, 3:00 AM GMT+1 (Nov 10, 2026, 7:00 PM MST for the agent)')
  // The same zone, an unnamed instance zone or a name the browser does not know adds nothing.
  assert.equal(formatCronTimeWithInstance(at, 'America/Phoenix', 'en-US', 'America/Phoenix'), 'Nov 11, 2026, 9:00 AM MST')
  assert.equal(formatCronTimeWithInstance(at, null, 'en-US', 'Europe/Berlin'), 'Nov 11, 2026, 5:00 PM GMT+1')
  assert.equal(formatCronTimeWithInstance(at, 'Not/AZone', 'en-US', 'Europe/Berlin'), 'Nov 11, 2026, 5:00 PM GMT+1')
})

test('a paused job says so in place of its next run and is not polled as about to start', () => {
  const paused = { ...scheduled, pausedAt: '2026-11-11T08:00:00Z' }
  assert.equal(cronJobStatus(paused), 'Paused')
  assert.equal(cronJobStatus({ ...paused, lastRun: ended }), 'Paused')
  assert.equal(cronJobStatus({ ...paused, lastRun: { ...ended, status: 'running', completedAt: null } }), 'Running')
  assert.equal(cronNextRunText(paused, () => 'never shown'), 'Paused: no runs until it is resumed')
  assert.equal(cronScheduleSummary(paused, () => 'never shown'), 'Every day · continuous')
  assert.equal(cronJobIsSettling({ ...paused, pending: true }), false)
})

test('a calendar schedule reads as days and a time of day', () => {
  // The time of day in the browser's own clock style, as the next run beside it.
  const clock = (hour: number, minute: number) => new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', timeZone: 'UTC' }).format(Date.UTC(2000, 0, 1, hour, minute))
  assert.equal(cronCadenceText({ ...scheduled, localTime: '09:00', weekdays: 31 }), `Weekdays at ${clock(9, 0)}`)
  assert.equal(cronCadenceText({ ...scheduled, localTime: '18:30', weekdays: 127 }), `Every day at ${clock(18, 30)}`)
  assert.equal(cronCadenceText({ ...scheduled, intervalSeconds: 3_600 }), 'Every hour')
  assert.equal(cronCadenceText({ ...scheduled, intervalSeconds: 5_400 }), 'Every 1h 30m')
  assert.equal(cronCadenceText({ ...scheduled, localTime: '07:05', weekdays: 21 }), `Mon, Wed, Fri at ${clock(7, 5)}`)
  assert.equal(cronCadenceText({ ...scheduled, localTime: '09:00', weekdays: 31, oneShot: true }), 'One-shot')
  assert.equal(cronDaysText(96), 'Weekends')
  assert.equal(cronDaysText(64), 'Sun')
  assert.equal(cronScheduleSummary({ ...scheduled, localTime: '09:00', weekdays: 31 }, () => 'Nov 12, 9:00 AM'), `Weekdays at ${clock(9, 0)} · next Nov 12, 9:00 AM · continuous`)
})

test('delivery is stated per run: where it went, why not, or that it is pending', () => {
  assert.equal(cronDeliveryText({ status: 'succeeded', delivery: 'delivered', deliveryDetail: 'Shown in the conversation that created this job.' }, true), 'Shown in the conversation that created this job.')
  assert.equal(cronDeliveryText({ status: 'succeeded', delivery: 'nothing', deliveryDetail: 'The run had nothing to report.' }, true), 'Not delivered: the run had nothing to report.')
  assert.equal(cronDeliveryText({ status: 'succeeded', delivery: 'unavailable', deliveryDetail: 'The conversation that created this job no longer exists.' }, false),
    'Could not be delivered: the conversation that created this job no longer exists.')
  assert.equal(cronDeliveryText({ status: 'succeeded', delivery: null }, true), 'Delivery pending.')
  assert.equal(cronDeliveryText({ status: 'running', delivery: null }, true), null)
  assert.equal(cronDeliveryText({ status: 'succeeded', delivery: null }, false), null)
  // An ended run awaiting its delivery keeps the list fresh.
  assert.equal(cronJobIsSettling({ ...scheduled, deliverToOrigin: true, lastRun: ended }), true)
  assert.equal(cronJobIsSettling({ ...scheduled, deliverToOrigin: true, lastRun: { ...ended, delivery: 'delivered' } }), false)
})

test('the decoders accept schedule, origin and delivery fields and refuse malformed ones', () => {
  const wire = { ...scheduled, pausedAt: null, localTime: '09:00', weekdays: 31, deliverToOrigin: true,
    origin: { kind: 'channel', title: 'Build room', available: true }, lastRun: { ...ended, delivery: 'delivered', deliveryDetail: 'Posted.', deliveredAt: '2026-11-11T09:00:05Z' } }
  assert.equal(decodeCronJob(wire, 'agent').origin?.title, 'Build room')
  assert.equal(decodeCronJob({ ...wire, localTime: null, weekdays: null, origin: null }, 'agent').localTime, null)
  for (const bad of [{ localTime: '9:00' }, { localTime: '25:00' }, { weekdays: 0 }, { weekdays: 128 }, { weekdays: null }, { pausedAt: 'yesterday' },
    { deliverToOrigin: 'yes' }, { origin: { kind: 'email', title: null, available: true } }, { lastRun: { ...ended, delivery: 'sent' } }])
    assert.throws(() => decodeCronJob({ ...wire, ...bad }, 'agent'), /invalid/)
  const run = { id: '44444444-4444-4444-8444-444444444402', status: 'succeeded', scheduledFor: '2026-11-11T09:00:00Z', startedAt: '2026-11-11T09:00:01Z',
    completedAt: '2026-11-11T09:00:04Z', error: null, timedOut: false, delivery: 'nothing', deliveryDetail: 'The run had nothing to report.', deliveredAt: '2026-11-11T09:00:05Z' }
  assert.equal(decodeCronRuns({ items: [run] })[0]!.delivery, 'nothing')
  for (const bad of [null, { items: null }, { items: [{ ...run, id: 'run' }] }, { items: [{ ...run, status: 'done' }] }, { items: [{ ...run, timedOut: null }] }])
    assert.throws(() => decodeCronRuns(bad), /invalid/)
})

test('a chosen channel is named, never by ID, decoded strictly, and is the job\'s one destination', () => {
  const ops = { id: '55555555-5555-4555-8555-555555555501', displayName: 'Ops room', channelName: 'ops', thread: false }
  assert.equal(cronChannelLabel(ops), 'Ops room (#ops)')
  assert.equal(cronChannelLabel({ ...ops, thread: true }), 'Ops room (a thread in #ops)')
  assert.equal(cronChannelLabel({ ...ops, channelName: null }), 'Ops room')
  const wire = { ...scheduled, deliverToOrigin: false, origin: null, deliveryBinding: { ...ops, unavailable: null } }
  const job = decodeCronJob(wire, 'agent')
  assert.equal(cronDestinationText(job), 'Results: the channel Ops room (#ops)')
  assert.equal(cronDestinationText({ ...job, deliveryBinding: { ...ops, unavailable: 'This channel binding is disabled.' } }),
    'Results: the channel Ops room (#ops), unreachable now: this channel binding is disabled.')
  assert.equal(cronDestinationText({ ...job, deliveryBinding: null }), 'Results: Run history only')
  assert.equal(cronDestinationText({ deliverToOrigin: true, deliveryBinding: null, origin: { kind: 'conversation', title: 'Planning', available: false } }),
    'Results: the conversation “Planning”, which can no longer be reached')
  // A finished run awaiting delivery to the channel keeps the list fresh.
  assert.equal(cronJobIsSettling({ ...job, lastRun: ended }), true)
  for (const bad of [{ deliveryBinding: { ...ops, id: 'ops' } }, { deliveryBinding: { ...ops, unavailable: 3 } }, { deliveryBinding: { ...ops, thread: 'no' } },
    { deliveryBinding: { ...ops, unavailable: null }, deliverToOrigin: true }])
    assert.throws(() => decodeCronJob({ ...wire, ...bad }, 'agent'), /invalid/)

  // Offered channels and the ones not offered, each with its reason.
  const forum = { ...ops, id: '55555555-5555-4555-8555-555555555502', displayName: 'Ideas', channelName: 'ideas', memoryLookupsBlocked: false,
    unavailable: 'This is a forum, where every message needs a post of its own; results go only to a text channel or thread.' }
  assert.deepEqual(decodeCronDeliveryChannels({ items: [{ ...ops, memoryLookupsBlocked: true, unavailable: null }, forum] }),
    [{ ...ops, memoryLookupsBlocked: true, unavailable: null }, forum])
  for (const bad of [null, { items: [ops] }, { items: [{ ...ops, displayName: '', memoryLookupsBlocked: false, unavailable: null }] },
    { items: [{ ...ops, memoryLookupsBlocked: false }] }, { items: [{ ...forum, unavailable: 7 }] }])
    assert.throws(() => decodeCronDeliveryChannels(bad), /invalid/)
})
