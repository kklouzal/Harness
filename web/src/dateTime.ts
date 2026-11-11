// One way to show a moment everywhere in the web app: the reader's locale and time zone (the browser's, which may
// differ from the node time zone the server schedules by), a spelled month so day/month order is never a guess, and
// no seconds. "Nov 9, 2026, 8:02 AM" in en-US.
const dateTimeFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' })
const timeFormat = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' })

/** A timestamp (ISO string, epoch milliseconds or Date) as local date and time; an unreadable one as itself. */
export function formatDateTime(value: string | number | Date): string {
  const date = value instanceof Date ? value : new Date(value)
  return Number.isNaN(date.getTime()) ? String(value) : dateTimeFormat.format(date)
}

/** The time of day alone, in the same style, where a nearby heading already gives the date ("8:02 AM" in en-US). */
export function formatTime(value: string | number | Date): string {
  const date = value instanceof Date ? value : new Date(value)
  return Number.isNaN(date.getTime()) ? String(value) : timeFormat.format(date)
}
