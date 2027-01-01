// How wide Chat's conversation list is, or that it is shut, remembered in this browser for whoever uses it: like the theme it
// is a preference of the screen, not account data.

/** Deliberately outside the per-account `harness:<instance>:<user>:` keys (accountStorage.ts). */
const RAIL_WIDTH_KEY = 'harness:rail'

/** `width` in pixels, null for the usual one, which follows the window. A shut list keeps the width it opens with again. */
export type RailWidth = Readonly<{ width: number | null; shut: boolean }>
export const usualRailWidth: RailWidth = { width: null, shut: false }
export type RailLimits = Readonly<{ least: number; most: number }>

/** One press of an arrow key. */
const STEP = 16

export function readRailWidth(storage: () => Pick<Storage, 'getItem'>): RailWidth {
  try {
    const stored = JSON.parse(storage().getItem(RAIL_WIDTH_KEY) ?? 'null') as { width?: unknown; shut?: unknown } | null
    const width = stored?.width
    return { width: typeof width === 'number' && width > 0 && width < 10_000 ? width : null, shut: stored?.shut === true }
  } catch { return usualRailWidth }
}

export function writeRailWidth(storage: () => Pick<Storage, 'setItem' | 'removeItem'>, { width, shut }: RailWidth): void {
  try {
    if (width === null && !shut) storage().removeItem(RAIL_WIDTH_KEY)
    else storage().setItem(RAIL_WIDTH_KEY, JSON.stringify({ width, shut }))
  } catch { /* The width then lasts for this page only. */ }
}

/** The list with its edge dragged to `edge`: shut once less than half of the narrowest is left. */
export const railWidthAt = (edge: number, { least, most }: RailLimits, before: RailWidth): RailWidth =>
  edge < least / 2 ? { width: before.width, shut: true } : { width: Math.round(Math.max(least, Math.min(most, edge))), shut: false }

/** The list after a key on its edge; null for any other key. `shown` is its width now. */
export function steppedRailWidth(key: string, now: RailWidth, shown: number, { least, most }: RailLimits): RailWidth | null {
  const at = (width: number): RailWidth => ({ width: Math.round(Math.max(least, Math.min(most, width))), shut: false })
  switch (key) {
    case 'Enter': return { ...now, shut: !now.shut }
    case 'ArrowRight': return now.shut ? { ...now, shut: false } : at(shown + STEP)
    case 'ArrowLeft': return now.shut || shown <= least + 0.5 ? { ...now, shut: true } : at(shown - STEP)
    case 'Home': return at(least)
    case 'End': return at(most)
    default: return null
  }
}
