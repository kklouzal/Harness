import { isRecord } from './jsonValues.ts'

const goalAlias = /^g[1-9][0-9]*$/
const detailAlias = /^d[1-9][0-9]*$/

function optionalReference(value: unknown, pattern: RegExp): boolean {
  return value === undefined ||
    typeof value === 'string' && value.length <= 20 && pattern.test(value)
}

// Aliases are optional for persisted projections written before relationship metadata.
export function validGoalReferences(goal: Record<string, unknown>): boolean {
  return optionalReference(goal.goalRef, goalAlias) && optionalReference(goal.parentRef, goalAlias) &&
    (goal.constraintRefs === undefined || Array.isArray(goal.constraintRefs) &&
      goal.constraintRefs.length <= 1024 && new Set(goal.constraintRefs).size === goal.constraintRefs.length &&
      goal.constraintRefs.every((value) => value !== undefined && optionalReference(value, detailAlias))) &&
    Array.isArray(goal.details) && goal.details.every((detail: unknown) =>
      isRecord(detail) &&
      (detail.supportPending === undefined || typeof detail.supportPending === 'boolean') &&
      optionalReference(detail.detailRef, detailAlias) &&
      optionalReference(detail.relatedGoalRef, goalAlias))
}

// Both snapshots and paged history can omit parents outside the working view.
// Inspect each in-view link once instead of retraversing shared ancestors for
// every descendant. This is iterative so a deep chain does not consume stack.
export function hasGoalParentCycle(parents: ReadonlyMap<string, string | null | undefined>): boolean {
  const finished = new Set<string>()
  for (const start of parents.keys()) {
    if (finished.has(start)) continue
    const branch = new Set<string>()
    let current: string | null | undefined = start
    while (current && parents.has(current) && !finished.has(current)) {
      if (branch.has(current)) return true
      branch.add(current)
      current = parents.get(current)
    }
    for (const id of branch) finished.add(id)
  }
  return false
}
