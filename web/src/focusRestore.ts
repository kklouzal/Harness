// Keyboard focus across a request. A control that disables itself while its request runs loses focus to <body>, and the
// browser does not give it back when the control is enabled again: the next Tab then starts from the top of the page.
import { useEffect, useRef, type SyntheticEvent } from 'react'

type RestoreOptions = FocusOptions & { formField?: boolean }

/** In the page and not hidden, by itself or by something around it. */
const shown = (element: HTMLElement) => element.getClientRects().length > 0

/**
 * Call before the work starts; call the returned function when it has ended and its state updates are queued. If focus
 * was dropped meanwhile, it returns to the control that had it. When that control is gone, hidden or still disabled (a
 * Save button whose form now holds nothing to save), it goes to the first usable field of the control's form, or, with
 * the form gone or hidden too, to `fallback()`. Focus that moved somewhere by itself (a dialog, an error field) is left
 * where it is, and only brought into view. With `preventScroll` nothing scrolls: for work that shows its own result
 * elsewhere. With `formField: false` the form is skipped: for a control inside a form that is about something else.
 */
export function rememberFocus(fallback?: () => HTMLElement | null | undefined, options?: RestoreOptions): () => void {
  const active = document.activeElement instanceof HTMLElement && document.activeElement !== document.body ? document.activeElement : null
  const form = active?.closest('form') ?? null
  return () => {
    // After the commit that re-enables the control: a frame, then a task, so a scheduled render has run.
    requestAnimationFrame(() => setTimeout(() => {
      const focused = document.activeElement
      // On a pane around the control: catchDroppedFocus kept it there while the control was disabled.
      const caught = focused !== null && focused !== active && focused.contains(active)
      if (focused !== null && focused !== document.body && !caught) {
        // Focus never left, but what the work added to the page may have pushed the control out of sight.
        if (!options?.preventScroll) focused.scrollIntoView({ block: 'nearest' })
        return
      }
      const usable = active !== null && shown(active) && !(active as HTMLElement & { disabled?: boolean }).disabled
      const field = form && options?.formField !== false
        ? [...form.querySelectorAll<HTMLElement>('input:enabled, textarea:enabled, select:enabled')].find(shown) : null
      const target = usable ? active : field ?? fallback?.()
      target?.focus(options)
    }, 0))
  }
}

/**
 * The nearest section, card or dialog around the focused control that is still shown when asked, focusable by script.
 * Null while something has the focus: a pane that caught it is nearer.
 */
function placeAroundFocus(): () => HTMLElement | null {
  const around: HTMLElement[] = []
  const place = 'section, article, dialog'
  for (let next = document.activeElement?.closest<HTMLElement>(place); next; next = next.parentElement?.closest<HTMLElement>(place)) around.push(next)
  return () => document.activeElement === null || document.activeElement === document.body ? focusableByScript(around.find(shown) ?? null) : null
}

/**
 * The same action, giving focus back when it ends. For a control that its own success removes, such as Retry in an
 * error banner: when the control is gone, focus goes to the nearest section, card or dialog around it that is still
 * shown, so the next Tab continues there.
 */
export const keepingFocus = <Given extends unknown[], Result>(work: (...given: Given) => Promise<Result>, options?: RestoreOptions) => (...given: Given): Promise<Result> => {
  const restoreFocus = rememberFocus(placeAroundFocus(), options)
  return work(...given).finally(restoreFocus)
}

/** keepingFocus as an event handler, which passes nothing on. */
export const keepFocusInSection = (work: () => Promise<unknown>) => (): void => { void keepingFocus(work)() }

/** Focus for a place chosen by the caller, only when it was dropped: call once the work has ended. For a long form,
 * where rememberFocus's first field would scroll its result out of sight. */
export function focusIfDropped(target: () => HTMLElement | null | undefined, options?: FocusOptions): void {
  requestAnimationFrame(() => setTimeout(() => {
    if (document.activeElement === null || document.activeElement === document.body) target()?.focus(options)
  }, 0))
}

/**
 * The click handler of a pane whose buttons remove or disable themselves (Dismiss, Retry, Check now): the pane then has
 * the focus, so the next Tab continues in it. rememberFocus, where a press uses it too, still returns to the button.
 */
export function catchDroppedFocus(event: SyntheticEvent<HTMLElement>): void {
  const pane = event.currentTarget
  if (!(event.target instanceof Element && event.target.closest('button'))) return
  focusIfDropped(() => focusableByScript(pane), { preventScroll: true })
}

/**
 * rememberFocus for work an effect owns, such as reading a further page: call the result in the press that starts it,
 * and focus comes back once `busy` has ended, to `fallback()` or the nearest place still shown when the control is gone.
 * What was read stays where it is; nothing scrolls.
 */
export function useFocusAfter(busy: boolean): (fallback?: () => HTMLElement | null | undefined) => void {
  const restore = useRef<(() => void) | null>(null)
  useEffect(() => {
    if (busy) return
    restore.current?.()
    restore.current = null
  }, [busy])
  return (fallback = placeAroundFocus()) => { restore.current = rememberFocus(fallback, { preventScroll: true, formField: false }) }
}

/** A section or pane as a place for focus to go: focusable by script, never a tab stop. */
export function focusableByScript(element: HTMLElement | null): HTMLElement | null {
  if (element && !element.hasAttribute('tabindex')) element.tabIndex = -1
  return element
}

/**
 * For a press that opens a modal dialog from a control that is hidden by the time the dialog closes: at phone width a
 * rail row's press also shows the content pane. The dialog gives focus back to its opener, which then cannot take it.
 * Call in the press handler: once the dialog has closed with focus nowhere, focus goes to the pane switch of the
 * control's workspace frame, where it goes after any other rail choice.
 */
export function keepFocusAfterDialog(): void {
  const frame = document.activeElement?.closest<HTMLElement>('.workspace-frame') ?? null
  if (!frame) return
  // After the render that opens the dialog.
  requestAnimationFrame(() => {
    document.querySelector<HTMLDialogElement>('dialog[open]')?.addEventListener('close', () => requestAnimationFrame(() => {
      if (document.activeElement === null || document.activeElement === document.body) frame.querySelector<HTMLElement>(':scope > .workspace-pane-switch > button')?.focus()
    }), { once: true })
  })
}
