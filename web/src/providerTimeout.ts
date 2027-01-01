/** A number of seconds in larger units, "15 minutes" or "1 hour 30 minutes"; null where seconds say it as well, or it is no such number. */
export function secondsInWords(seconds: number): string | null {
  if (!Number.isSafeInteger(seconds) || seconds < 60) return null
  const parts: [number, string][] = [[Math.floor(seconds / 3600), 'hour'], [Math.floor(seconds / 60) % 60, 'minute'], [seconds % 60, 'second']]
  return parts.filter(([count]) => count > 0).map(([count, unit]) => `${count} ${unit}${count === 1 ? '' : 's'}`).join(' ')
}

/** What a typed timeout amounts to, "900 = 15 minutes. "; empty when there is nothing to add. */
export function timeoutReading(typed: string): string {
  const words = typed.trim() === '' ? null : secondsInWords(Number(typed))
  return words === null ? '' : `${Number(typed).toLocaleString()} = ${words}. `
}
