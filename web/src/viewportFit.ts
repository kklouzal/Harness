// Keeps the app inside the part of the page a person can see while an on-screen keyboard is open.
//
// Chrome and Firefox on Android shrink the layout viewport for the keyboard (index.html asks for
// `interactive-widget=resizes-content`), so the shell's `100dvh` already fits. iOS Safari ignores that key: the layout
// viewport keeps its height, the keyboard covers its lower part, and Safari pans the page so the focused field shows,
// which takes the top bar and the conversation header off the screen. There only the visual viewport
// (`window.visualViewport`) knows the visible rectangle, so while it is smaller than the layout viewport (or panned
// down) the shell takes its height and is moved down with the pan; nothing is changed while the person has zoomed in,
// where panning is what they asked for.
//
// The same reading decides whether the visible height is short (`data-viewport-short`): the compact chat layout of
// styles.css applies while the keyboard is up on either platform, and on any short window.

/** What the root element carries: the visible rectangle when it differs from the layout viewport, and the short flag. */
export type ViewportFit = {
  /** Null while the layout viewport is what the person sees (no keyboard over it, no pan, or zoomed in). */
  visible: { height: number, offsetTop: number, pageTop: number } | null
  short: boolean
}

export type ViewportReading = {
  /** The layout viewport's height (`document.documentElement.clientHeight`): unchanged by the iOS keyboard. */
  layoutHeight: number
  visual: { height: number, offsetTop: number, pageTop: number, scale: number } | null
}

/** Visible heights at or below this use the compact chat layout (with the width rule in styles.css). */
export const shortViewportHeight = 620

export function viewportFit(reading: ViewportReading): ViewportFit {
  const visual = reading.visual
  const usable = visual !== null && Number.isFinite(visual.height) && visual.height > 0
    && Math.abs(visual.scale - 1) < 0.01
    && (visual.height < reading.layoutHeight - 1 || visual.pageTop >= 1)
  const visible = usable
    ? { height: Math.round(visual.height), offsetTop: Math.max(0, Math.round(visual.offsetTop)), pageTop: Math.max(0, Math.round(visual.pageTop)) }
    : null
  return { visible, short: (visible?.height ?? reading.layoutHeight) <= shortViewportHeight }
}

type FitWindow = Pick<Window, 'addEventListener' | 'removeEventListener' | 'requestAnimationFrame' | 'cancelAnimationFrame'> & {
  visualViewport: Pick<VisualViewport, 'height' | 'offsetTop' | 'pageTop' | 'scale' | 'addEventListener' | 'removeEventListener'> | null
  document: { documentElement: HTMLElement }
}

/** Applies `viewportFit` to the root element now and after every viewport change; returns the cleanup. */
export function installViewportFit(win: FitWindow): () => void {
  const root = win.document.documentElement
  let frame = 0
  let applied = ''
  const apply = () => {
    frame = 0
    const visual = win.visualViewport
    const fit = viewportFit({
      layoutHeight: root.clientHeight,
      visual: visual ? { height: visual.height, offsetTop: visual.offsetTop, pageTop: visual.pageTop, scale: visual.scale } : null,
    })
    const key = JSON.stringify(fit)
    if (key === applied) return
    applied = key
    root.toggleAttribute('data-viewport-short', fit.short)
    root.toggleAttribute('data-visual-viewport', fit.visible !== null)
    if (fit.visible) {
      root.style.setProperty('--visual-viewport-height', `${fit.visible.height}px`)
      root.style.setProperty('--visual-viewport-offset-top', `${fit.visible.offsetTop}px`)
      root.style.setProperty('--visual-viewport-page-top', `${fit.visible.pageTop}px`)
    } else {
      for (const name of ['--visual-viewport-height', '--visual-viewport-offset-top', '--visual-viewport-page-top']) root.style.removeProperty(name)
    }
  }
  // Safari reports the keyboard's animation as a run of resize and scroll events: one reading per frame.
  const schedule = () => { if (frame === 0) frame = win.requestAnimationFrame(apply) }
  apply()
  win.addEventListener('resize', schedule)
  win.addEventListener('scroll', schedule, { passive: true })
  win.visualViewport?.addEventListener('resize', schedule)
  win.visualViewport?.addEventListener('scroll', schedule)
  return () => {
    if (frame !== 0) win.cancelAnimationFrame(frame)
    win.removeEventListener('resize', schedule)
    win.removeEventListener('scroll', schedule)
    win.visualViewport?.removeEventListener('resize', schedule)
    win.visualViewport?.removeEventListener('scroll', schedule)
  }
}
