export type ShellHealth = 'checking' | 'ready' | 'unavailable'

export function compactModelName(model: string | null | undefined): string {
  if (!model) return 'checking'
  const parts = model.split(/[\\/]/).filter(Boolean)
  return parts.at(-1) ?? model
}

export function shellHealthLabel(api: ShellHealth, database: ShellHealth): string {
  if (api === 'unavailable' || database === 'unavailable') return 'System issue'
  if (api === 'checking' || database === 'checking') return 'Checking system'
  return 'System ready'
}
