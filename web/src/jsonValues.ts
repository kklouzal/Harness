// Shared shape check only. Each API decoder retains its own field and limit rules.
export const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)
