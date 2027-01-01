import { createElement, useEffect, useRef, useState } from 'react'
import type { WorkingScene } from './providerTelemetry.ts'

// The little cat beside "<agent> working…". Plain ASCII, which every monospace font has in one width, and every frame has the same
// size, so nothing around it moves. React draws it once: afterwards a timer writes each frame into its text node, and only while
// it can be seen. It says nothing the text beside it does not say, so screen readers are not told of it.

/** The size of every frame, which styles.css sets aside (.working-figure). */
export const FIGURE_COLUMNS = 13, FIGURE_ROWS = 3

type Frame = { text: string; ms: number }

/** One frame: the cat with these eyes (5 characters) and what stands to the right of each of its three rows. */
function cat(ms: number, eyes: string, ...beside: string[]): Frame {
  const rows = [' /\\_/\\ ', `(${eyes})`, ' > ^ < ']
  return { ms, text: rows.map((row, index) => (row + (beside[index] ?? '')).padEnd(FIGURE_COLUMNS)).join('\n') }
}

const AHEAD = ' o.o ', LEFT = 'o.o  ', RIGHT = '  o.o', SHUT = ' -.- ', WIDE = ' O.O '

/** The frames of each scene, played round and round. The first one stands alone where motion is not wanted. */
export const figureScenes: Record<WorkingScene, readonly Frame[]> = {
  // Looks around, blinks and waves its tail.
  waiting: [
    cat(900, AHEAD, '', '', '~'), cat(160, SHUT, '', '', '~'), cat(700, AHEAD, '', '', '\''), cat(800, LEFT, '', '', '~'),
    cat(500, AHEAD, '', '', '\''), cat(800, RIGHT, '', '', '~'), cat(160, SHUT, '', '', '~'), cat(600, AHEAD, '', '', '\''),
  ],
  // Reads a page, line by line.
  reading: [
    cat(400, RIGHT, ' .--.', ' |- |', ' |__|'), cat(400, RIGHT, ' .--.', ' |--|', ' |__|'), cat(400, RIGHT, ' .--.', ' |= |', ' |__|'),
    cat(400, RIGHT, ' .--.', ' |==|', ' |__|'), cat(160, ' -.- ', ' .--.', ' |==|', ' |__|'), cat(300, RIGHT, ' .--.', ' |  |', ' |__|'),
  ],
  // A thought rises from it, and now and then it is a good one.
  thinking: [
    cat(500, SHUT, '', ' .'), cat(500, SHUT, '  o', ' .'), cat(900, SHUT, '  o O', ' .'), cat(400, AHEAD, '    O'), cat(500, AHEAD),
    cat(500, SHUT, '', ' .'), cat(500, SHUT, '  o', ' .'), cat(500, SHUT, '  o O', ' .'), cat(900, WIDE, '  o !', ' .'), cat(500, AHEAD),
  ],
  // Its pencil goes along a line.
  writing: [
    ...[0, 1, 2, 3, 4].map((at) => cat(260, RIGHT, '', ' '.repeat(at + 1) + '/', '~'.repeat(at) + '\'')), cat(300, AHEAD, '', '     /', '~~~~~'), cat(160, SHUT, '', '     /', '~~~~~'),
  ],
  // Rolls a ball of wool away and back.
  tool: [
    cat(300, AHEAD, '', '', '@'), cat(200, RIGHT, '', '', ' @'), cat(200, RIGHT, '', '', '  @'), cat(200, RIGHT, '', '', '   @'), cat(260, RIGHT, '', '', '    @'),
    cat(200, RIGHT, '', '', '   @'), cat(200, RIGHT, '', '', '  @'), cat(200, AHEAD, '', '', ' @'), cat(160, SHUT, '', '', '@'),
  ],
  // Sleeps until its helpers come back.
  team: [cat(700, SHUT), cat(700, SHUT, '', ' z'), cat(700, SHUT, '  z', ' z'), cat(1100, SHUT, '  z Z', ' z'), cat(700, SHUT, '    Z')],
}

/** Plays `scene()` in `text`, asking again before each frame, and returns what ends it. */
function play(figure: HTMLElement, text: Text, scene: () => WorkingScene): () => void {
  const still = window.matchMedia('(prefers-reduced-motion: reduce)')
  let shown: WorkingScene | null = null, index = 0, timer: number | undefined, onScreen = true
  const step = () => {
    const now = scene(), frames = figureScenes[now]
    index = now === shown && !still.matches ? (index + 1) % frames.length : 0
    shown = now
    const frame = frames[index]!
    if (text.data !== frame.text) text.data = frame.text
    // A scene that changes during a frame starts with the next one, so that a step of a few milliseconds does not flicker.
    timer = window.setTimeout(step, frame.ms)
  }
  const run = () => {
    window.clearTimeout(timer)
    if (onScreen && !document.hidden) step()
  }
  const view = new IntersectionObserver((entries) => {
    const visible = entries.at(-1)!.isIntersecting
    if (visible === onScreen) return
    onScreen = visible
    run()
  })
  view.observe(figure)
  document.addEventListener('visibilitychange', run)
  run()
  return () => {
    window.clearTimeout(timer)
    view.disconnect()
    document.removeEventListener('visibilitychange', run)
  }
}

export function WorkingFigure({ scene }: { scene: WorkingScene }) {
  const figure = useRef<HTMLPreElement>(null)
  const current = useRef(scene)
  // What React draws never changes; the timer owns the text from then on.
  const [first] = useState(() => figureScenes[scene][0]!.text)
  useEffect(() => { current.current = scene }, [scene])
  useEffect(() => {
    const text = figure.current?.firstChild
    return text instanceof Text ? play(figure.current!, text, () => current.current) : undefined
  }, [])
  return createElement('pre', { 'aria-hidden': true, className: 'working-figure', ref: figure }, first)
}
