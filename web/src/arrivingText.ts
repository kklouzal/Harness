import { createElement, useLayoutEffect, useRef, type ReactNode, type RefObject } from 'react'

// Text that is being written fades in, letter after letter. The letters are in the document at once, as any other text: only
// their colour is painted weaker for a moment, through CSS highlights (`[data-arriving]::highlight(arriving-n)` in styles.css).
// So nothing is added to the page or measured in it, and selecting, copying, searching and screen readers work as always. A
// browser without highlights shows the letters at once.

/** How long one letter takes from invisible to solid. */
const FADE_MS = 100
/** Letters that come together start one after the other, this far apart, and the last of them at most SPREAD_MS after it came. */
const LETTER_MS = 12
const SPREAD_MS = 120
/** The steps from invisible (0) to solid, one highlight each (styles.css has as many rules). */
const ARRIVING_STEPS = 8
/** Longer than a stream's first piece, or than what comes between two frames: text that was there before (an opened chat, a
 * connection or a tab that came back) or a whole reply at once. It is shown as it is. */
const FIRST_LETTERS = 64
const LETTERS_AT_ONCE = 400

/** Letters `from` to `to` of a text, the first starting at `at` and each next one `step` ms later. */
export type Arrival = { from: number; to: number; at: number; step: number }

/** Adds letters that came at `now`: after those that still wait for their turn, and never far behind. */
export function withArrival(arrivals: readonly Arrival[], from: number, to: number, now: number): Arrival[] {
  const last = arrivals.at(-1)
  const at = Math.min(now + SPREAD_MS, Math.max(now, last ? last.at + (last.to - last.from) * last.step : now))
  return [...arrivals, { from, to, at, step: Math.min(LETTER_MS, (now + SPREAD_MS - at) / (to - from)) }]
}

/** How many letters, counted from the start of the text, had started by `time`. Later letters never start earlier. */
export function startedBy(arrivals: readonly Arrival[], time: number, length: number): number {
  for (const { from, to, at, step } of arrivals) {
    if (time < at) return from
    if (time < at + (to - from - 1) * step) return from + Math.floor((time - at) / step) + 1
  }
  return length
}

/** The arrivals of which a letter is not solid yet. */
export const unsettled = (arrivals: readonly Arrival[], now: number) =>
  arrivals.filter(({ from, to, at, step }) => now < at + (to - from - 1) * step + FADE_MS)

/**
 * Where the letters of `before` stand in `after`, when the new text is not just the old one with more behind it: Markdown that
 * became complete loses its signs (`**bold` to "bold"), and a line can turn into a list or a table. `at(i)` is the place of old
 * letter i, or of the next one that is still there; what stands behind the last old letter is new. A letter whose place is
 * unclear counts as old, so that none fades twice.
 */
export function movedLetters(before: string, after: string): { at: (index: number) => number; end: number } {
  let same = 0
  while (same < before.length && before[same] === after[same]) same++
  const places: number[] = []
  let next = same
  for (let index = same; index < before.length; index++) {
    const found = after.indexOf(before[index]!, next)
    // Signs that went are few: a match far away is another letter.
    if (found >= 0 && found - next <= 8) { places[index - same] = found; next = found + 1 } else places[index - same] = -1
  }
  const end = next
  for (let index = places.length - 1, following = end; index >= 0; index--) places[index] = following = places[index]! >= 0 ? places[index]! : following
  return { end, at: (index) => index < same ? index : places[index - same] ?? end }
}

type Letters = { node: Text; from: number }

/** One element whose text arrives. */
class ArrivingText {
  private readonly element: HTMLElement
  // The text from `anchor` on, a direct child that has the same text before it as when it was chosen. Null: from the start.
  private anchor: ChildNode | null = null
  private text: string | null = null
  private letters: Letters[] = []
  private arrivals: Arrival[] = []
  private changed = false
  private unseen = false

  /** `standing`: the text it has now was shown before, in another element. Only what comes after it fades. */
  constructor(element: HTMLElement, standing: boolean) {
    this.element = element
    if (standing) this.text = this.read()
  }

  /** After each commit of the element. The next frame, before it is drawn, looks for new letters: once for all its commits. */
  update() {
    this.changed = true
    this.unseen ||= document.hidden
    texts.add(this)
    schedule()
  }

  /** The text nodes from the anchor on. A button among them (Copy, on a code block) is not part of the text. */
  private read(): string {
    this.letters = []
    const parts: string[] = []
    let length = 0
    const walker = document.createTreeWalker(this.element, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT,
      (node) => node.nodeName === 'BUTTON' ? NodeFilter.FILTER_REJECT : node.nodeType === Node.TEXT_NODE ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP)
    if (this.anchor) walker.currentNode = this.anchor
    if (this.anchor?.nodeType !== Node.TEXT_NODE) walker.nextNode()
    // The first node is an element where there is no text at all.
    for (let node: Node | null = walker.currentNode; node?.nodeType === Node.TEXT_NODE; node = walker.nextNode()) {
      const { data } = node as Text
      this.letters.push({ node: node as Text, from: length })
      parts.push(data)
      length += data.length
    }
    return parts.join('')
  }

  /** Finds the letters that came since the last look. */
  private look(now: number) {
    const before = this.text
    let known = 0
    if (this.anchor && this.anchor.parentNode !== this.element) {
      // Finished blocks were drawn anew: the whole text is read once, and what was read before stands at its end.
      this.anchor = null
      this.text = this.read()
      known = this.text.lastIndexOf(before!)
      this.move((index) => index + known)
      known = known < 0 ? 0 : known + before!.length
    } else {
      this.text = this.read()
      if (before === this.text) return
      if (before === null || this.text.startsWith(before)) known = before?.length ?? 0
      else {
        const { at, end } = movedLetters(before, this.text)
        this.move((index) => Math.min(at(index), end))
        known = end
      }
    }
    const count = this.text.length - known
    if (count > (known === 0 ? FIRST_LETTERS : LETTERS_AT_ONCE) || this.unseen || noFade?.matches) this.arrivals = []
    else if (count > 0) this.arrivals = withArrival(unsettled(this.arrivals, now), known, this.text.length, now)
    this.moveAnchor()
  }

  private move(place: (index: number) => number) {
    this.arrivals = this.arrivals.map((arrival) => ({ ...arrival, from: place(arrival.from), to: place(arrival.to) })).filter(({ from, to }) => from >= 0 && to > from)
  }

  /** Lets go of finished blocks, so that a piece of a long answer costs no more than one of a short answer. */
  private moveAnchor() {
    const { childNodes } = this.element
    if (childNodes.length < 24) return
    const anchor = childNodes[childNodes.length - 12]!
    const first = anchor === this.anchor ? -1 : this.letters.findIndex(({ node }) => anchor.contains(node))
    if (first < 0) return
    const { from } = this.letters[first]!
    if (this.arrivals.some((arrival) => arrival.from < from)) return
    this.anchor = anchor
    this.text = this.text!.slice(from)
    this.letters = this.letters.slice(first).map((letters) => ({ ...letters, from: letters.from - from }))
    this.move((index) => index - from)
  }

  /** Puts the letters of each step into its highlight. False once all are solid. */
  paint(now: number): boolean {
    if (this.changed) this.look(now)
    this.changed = this.unseen = false
    this.arrivals = unsettled(this.arrivals, now)
    if (this.arrivals.length === 0) return false
    // Only a text that letters have come to carries the attribute the highlights' rules ask for; it stays, as taking it away styles the whole text anew.
    this.element.dataset.arriving = ''
    let to = this.text!.length
    for (let step = 0; step < ARRIVING_STEPS; step++) {
      const from = Math.min(to, startedBy(this.arrivals, now - FADE_MS * (step + 1) / ARRIVING_STEPS, this.text!.length))
      if (from < to) this.mark(steps[step]!, from, to)
      to = from
    }
    return true
  }

  private mark(highlight: Highlight, from: number, to: number) {
    for (let index = this.letters.length - 1; index >= 0; index--) {
      const { node, from: start } = this.letters[index]!
      if (start < to && start + node.data.length > from) highlight.add(new StaticRange({ startContainer: node, startOffset: Math.max(0, from - start),
        endContainer: node, endOffset: Math.min(node.data.length, to - start) }))
      if (start <= from) return
    }
  }
}

/** Where letters come solid. With forced colours a highlight is painted like a selection, whatever its rule says. */
const noFade = globalThis.matchMedia?.('(prefers-reduced-motion: reduce), (forced-colors: active)')
const supported = typeof Highlight === 'function' && typeof StaticRange === 'function' && globalThis.CSS?.highlights !== undefined
// The page's highlights belong to all texts together: one per step, filled anew in each frame while a letter fades.
const steps: Highlight[] = []
/** The texts that changed since the last frame or have letters on their way. */
const texts = new Set<ArrivingText>()
let frame = 0

function schedule() { frame ||= requestAnimationFrame(draw) }

function draw() {
  frame = 0
  const now = performance.now()
  while (steps.length < ARRIVING_STEPS) steps.push(new Highlight())
  for (const highlight of steps) highlight.clear()
  for (const text of texts) if (!text.paint(now)) texts.delete(text)
  steps.forEach((highlight, step) => {
    if (texts.size === 0) CSS.highlights.delete(`arriving-${step}`)
    else if (!CSS.highlights.has(`arriving-${step}`)) CSS.highlights.set(`arriving-${step}`, highlight)
  })
  if (texts.size > 0) schedule()
}

/**
 * Lets the text of `element` fade in as it grows, whatever renders it. Call it in the component that renders the text, so that
 * it runs after each of its commits. `standing`: the text it begins with was already shown elsewhere, and does not fade again.
 */
export function useArrivingText(element: RefObject<HTMLElement | null>, standing = false) {
  const text = useRef<ArrivingText | null>(null)
  useLayoutEffect(() => () => {
    if (text.current && texts.delete(text.current)) schedule()
    text.current = null
  }, [])
  useLayoutEffect(() => {
    if (supported && element.current) (text.current ??= new ArrivingText(element.current, standing)).update()
  })
}

/** Plain text that is being written: an element with that text, which fades in as it grows. */
export function ArrivingPlainText({ as, className, standing, text }: {
  as: 'p' | 'pre' | 'code' | 'span'; className?: string | undefined; standing?: boolean; text: string
}): ReactNode {
  const element = useRef<HTMLElement>(null)
  useArrivingText(element, standing)
  return createElement(as, { className, ref: element }, text)
}
