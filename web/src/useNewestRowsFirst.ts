import { startTransition, useCallback, useEffect, useMemo, useState } from 'react'

/** Rows shown at once when a conversation opens (more than a screen of them), and added with each further step. */
const FIRST_ROWS = 24

/**
 * A transcript's rows from the newest up: the first FIRST_ROWS in the commit that opens `transcriptKey`, the older ones in
 * steps right after it while the transcript is on the page, each its own short piece of work that input may interrupt.
 * The rows themselves (the same array) once all are shown. The view stays at the newest row meanwhile (useChatHistory).
 * The second value starts over, for a transcript that has left the page and will come back.
 */
export function useNewestRowsFirst<Row>(rows: Row[], transcriptKey: string, onPage: boolean): [Row[], () => void] {
  const [shown, setShown] = useState({ transcriptKey, count: FIRST_ROWS })
  if (shown.transcriptKey !== transcriptKey) setShown({ transcriptKey, count: FIRST_ROWS })
  const { count } = shown
  useEffect(() => {
    if (!onPage || rows.length === 0 || count === Infinity) return
    startTransition(() => setShown((current) => current.transcriptKey !== transcriptKey || current.count !== count ? current
      : { transcriptKey, count: count + FIRST_ROWS < rows.length ? count + FIRST_ROWS : Infinity }))
  }, [count, onPage, rows, transcriptKey])
  const startOver = useCallback(() => setShown((current) => current.count === FIRST_ROWS ? current : { ...current, count: FIRST_ROWS }), [])
  return [useMemo(() => count < rows.length ? rows.slice(-count) : rows, [count, rows]), startOver]
}
