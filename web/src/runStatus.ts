export function conciseTerminalRunStatus(
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled',
  error: string | null,
): string | null {
  if (status === 'failed') return error ? `Run failed: ${error}` : 'Run failed.'
  if (status === 'cancelled') return 'Run cancelled.'
  return null
}
