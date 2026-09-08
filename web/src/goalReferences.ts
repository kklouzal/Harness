// Aliases are optional for persisted projections written before relationship metadata.
export function validGoalReferences(goal: Record<string, unknown>): boolean {
  const ref = (value: unknown, prefix: string) => value === undefined ||
    typeof value === 'string' && value.length <= 20 && new RegExp(`^${prefix}[1-9][0-9]*$`).test(value)
  return ref(goal.goalRef, 'g') && ref(goal.parentRef, 'g') &&
    (goal.constraintRefs === undefined || Array.isArray(goal.constraintRefs) &&
      goal.constraintRefs.length <= 1024 && new Set(goal.constraintRefs).size === goal.constraintRefs.length &&
      goal.constraintRefs.every((value) => value !== undefined && ref(value, 'd'))) &&
    Array.isArray(goal.details) && goal.details.every((detail: unknown) =>
      detail !== null && typeof detail === 'object' && !Array.isArray(detail) &&
      ((detail as Record<string, unknown>).supportPending === undefined ||
        typeof (detail as Record<string, unknown>).supportPending === 'boolean') &&
      ref((detail as Record<string, unknown>).detailRef, 'd') &&
      ref((detail as Record<string, unknown>).relatedGoalRef, 'g'))
}
