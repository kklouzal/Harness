import { startTransition, useEffect, useMemo, useState } from 'react'

/** Rows shown at once when a conversation opens (more than a screen of them), and added with each further step. */
export const FIRST_ROWS = 24

/**
 * A transcript's rows from the newest up: the first FIRST_ROWS in the commit that opens `transcriptKey`, the older ones in
 * steps right after it, each its own short piece of work that input may interrupt. The rows themselves (the same array)
 * once all are shown. The view stays at the newest row meanwhile (useChatHistory).
 */
export function useNewestRowsFirst<Row>(rows: Row[], transcriptKey: string): Row[] {
  const [shown, setShown] = useState({ transcriptKey, count: FIRST_ROWS })
  if (shown.transcriptKey !== transcriptKey) setShown({ transcriptKey, count: FIRST_ROWS })
  const { count } = shown
  useEffect(() => {
    if (rows.length === 0 || count === Infinity) return
    startTransition(() => setShown((current) => current.transcriptKey !== transcriptKey || current.count !== count ? current
      : { transcriptKey, count: count + FIRST_ROWS < rows.length ? count + FIRST_ROWS : Infinity }))
  }, [count, rows, transcriptKey])
  return useMemo(() => count < rows.length ? rows.slice(-count) : rows, [count, rows])
}
