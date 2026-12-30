/**
 * Opens an agent's settings from a place that does not own navigation (its heartbeat in the Cron view). The Agents workspace,
 * which is always mounted, registers the opener.
 */
type Opener = (agentId: string) => void
let opener: Opener | null = null

export function setAgentEditorOpener(value: Opener | null): void {
  opener = value
}

export function openAgentHeartbeat(agentId: string): void {
  opener?.(agentId)
}
