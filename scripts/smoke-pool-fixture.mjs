// Runs a browser smoke's independent sections concurrently, a bounded number at a time. A section owns its browser
// context and fixture state, so running it beside another changes neither's isolation; the smokes are latency-bound
// (page loads, network round trips, timers), so sections overlap their waits. HARNESS_SMOKE_CONCURRENCY sets the bound
// (default 3; 1 runs the sections one after another, in order).
// HARNESS_SMOKE_SECTIONS (development only: "21,23") runs just those sections, numbered from 1 in the order they are added.
const configured = process.env.HARNESS_SMOKE_CONCURRENCY ?? '3'
const only = process.env.HARNESS_SMOKE_SECTIONS ? new Set(process.env.HARNESS_SMOKE_SECTIONS.split(',').map(Number)) : null
// A partial run passes with the other sections unrun: say so, so it is never taken for a gate.
if (only) console.warn(`HARNESS_SMOKE_SECTIONS=${process.env.HARNESS_SMOKE_SECTIONS}: only these sections run (development only, not a gate).`)
export const smokeConcurrency = Number(configured)
if (!Number.isInteger(smokeConcurrency) || smokeConcurrency < 1) throw new Error(`HARNESS_SMOKE_CONCURRENCY must be a positive integer, not ${configured}`)

/**
 * A pool: `add(task)` starts `task` once fewer than `limit` added tasks are running; `add(task, { exclusive: true })`
 * starts it only when no other task runs, and starts none beside it (for a section that changes fixture data the others
 * read). `settle()` waits for every added task and then throws the first failure, in the order the tasks were added.
 */
export function sectionPool(limit = smokeConcurrency) {
  const tasks = []
  let waiting = [], active = 0, exclusiveActive = false, added = 0
  const start = async (task, exclusive) => {
    while (exclusiveActive || active >= limit || (exclusive && active > 0)) await new Promise((resolve) => waiting.push(resolve))
    active++
    exclusiveActive = exclusive
    try { return await task() } finally {
      active--
      exclusiveActive = false
      const woken = waiting; waiting = []
      for (const wake of woken) wake()
    }
  }
  return {
    add(task, { exclusive = false } = {}) {
      added++
      if (only === null || only.has(added)) tasks.push(start(task, exclusive))
    },
    async settle() {
      const outcomes = await Promise.allSettled(tasks)
      const failed = outcomes.find((outcome) => outcome.status === 'rejected')
      if (failed) throw failed.reason
    },
  }
}
