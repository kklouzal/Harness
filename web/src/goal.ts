// The goal of a conversation (docs/commands.md, Goals): what the user set with /goal, and where it stands. This module owns the
// strict decoder of the snapshot's `goal` field and the words the goal is shown in.
import { hasServerText, isOneOf, isRecord } from './jsonValues.ts'

export type ConversationGoal = {
  text: string
  status: 'active' | 'paused' | 'met' | 'blocked'
  /** What met it, what blocks it or why it is paused. */
  reason: string | null
  /** Times the agent was sent on since the goal was set or resumed. */
  followUps: number
  maximumFollowUps: number
  /** Active, but a subagent, a background command or a timer goes on with the conversation first. */
  waiting: boolean
  setAt: string
}

/** The most follow-ups the setting takes (ConversationGoals.HighestMaximumFollowUps). */
export const MAXIMUM_GOAL_FOLLOW_UPS = 500
/** The longest goal (CommandNames.MaximumArgumentsLength). */
export const MAXIMUM_GOAL_CHARACTERS = 4_000

const statuses = ['active', 'paused', 'met', 'blocked'] as const
const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0

/** The snapshot leaves the field out when the conversation has no goal. */
export function isConversationGoal(value: unknown): value is ConversationGoal {
  return isRecord(value) && typeof value.text === 'string' && value.text.length <= MAXIMUM_GOAL_CHARACTERS && hasServerText(value.text)
    && isOneOf(statuses, value.status) && (value.reason === null || typeof value.reason === 'string')
    && isCount(value.followUps) && isCount(value.maximumFollowUps) && typeof value.waiting === 'boolean'
    && typeof value.setAt === 'string' && Number.isFinite(Date.parse(value.setAt))
}

/** Where the goal stands, in a few words; its reason is shown apart. */
export function goalStatusText(goal: ConversationGoal, runActive: boolean, questionOpen: boolean): string {
  switch (goal.status) {
    case 'met': return 'Met'
    case 'blocked': return 'Needs you'
    case 'paused': return 'Paused'
    case 'active': return runActive || !goal.waiting ? 'Active' : questionOpen ? 'Waiting for your answer' : 'Waiting for background work'
  }
}

/** How often the agent was sent on; null before the first time. */
export const goalFollowUpText = (goal: ConversationGoal): string | null => goal.status === 'active' && goal.followUps > 0
  ? `sent on ${goal.followUps} of ${goal.maximumFollowUps} times` : null

/** Whether /goal takes this as a goal, and not as one of its own words. */
export const isGoalText = (text: string): boolean => hasServerText(text) && text.trim().length <= MAXIMUM_GOAL_CHARACTERS
  && !/^\s*(?:pause|resume|stop)\s*$/i.test(text)
