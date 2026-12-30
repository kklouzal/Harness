/**
 * Opens a scheduled job's Run history from a place that does not own navigation (a "Scheduled job result" notice in a
 * transcript, whose agent is the one Chat shows; the agent editor, which names its agent). The app registers the opener; it resolves false when the job no longer exists (a one-shot job is removed
 * some days after its run) or cannot be read.
 */
type Opener = (jobId: string, agentId?: string) => Promise<boolean>
let opener: Opener | null = null

export function setCronHistoryOpener(value: Opener | null): void {
  opener = value
}

export function openCronHistory(jobId: string, agentId?: string): Promise<boolean> {
  return opener ? opener(jobId, agentId) : Promise.resolve(false)
}
