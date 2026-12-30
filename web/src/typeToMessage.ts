import { useEffect } from 'react'
import { isClosedList, panelOpen } from './escapeStop.ts'

// Typing on a conversation page starts the message: with the keyboard nowhere in particular, the message box takes the
// focus while the key is still going down, so the browser puts that first character (or the start of a composition) into
// it. Everything that can have a use for the key keeps it, and a conversation without a writable message box is left alone.

export type TypedKey = {
  key: string
  ctrlKey: boolean
  altKey: boolean
  metaKey: boolean
  /** AltGr types characters; Windows reports it as Ctrl+Alt. */
  altGraph: boolean
  /** The key belongs to an input method, which reports no character of its own yet. */
  composing: boolean
  /** Something on the page already used the key. */
  taken: boolean
}

/** Whether the key writes something. Space scrolls the page and presses buttons, so it never starts a message. */
export function writesText(press: TypedKey): boolean {
  if (press.taken || press.metaKey || ((press.ctrlKey || press.altKey) && !press.altGraph)) return false
  return press.composing || press.key === 'Dead' || press.key === 'Process' || (press.key !== ' ' && [...press.key].length === 1)
}

/** Controls with a use for letters: fields that take text, lists that search as one types, and a terminal. */
const usesLetters = [
  'input:not([type="checkbox"], [type="radio"], [type="button"], [type="submit"], [type="reset"], [type="file"])',
  'textarea', 'select', '[contenteditable]:not([contenteditable="false"])', 'iframe', '.xterm',
  ...['textbox', 'searchbox', 'combobox', 'spinbutton', 'listbox', 'menu', 'menubar', 'tree', 'grid', 'application'].map((role) => `[role="${role}"]`),
].join(', ')

/** The message box, when what is typed now can only be meant for it. `pointed` is the select last used with the mouse: once its list
 * is closed, letters would change the choice just made. Someone who came to a select with the keyboard searches it by letters. */
function freeMessageBox(pointed: Element | null): HTMLTextAreaElement | null {
  const box = document.querySelector<HTMLTextAreaElement>('textarea#message')
  if (!box || box.disabled || box.readOnly || box.getClientRects().length === 0) return null
  const user = document.activeElement?.closest(usesLetters)
  return user && !(user === pointed && isClosedList(user)) || panelOpen() ? null : box
}

/** Listens while `enabled`: typing and pasting outside any field go to the message box (`#message`). */
export function useTypeToMessage(enabled: boolean): void {
  useEffect(() => {
    if (!enabled) return
    let pointed: Element | null = null
    const pressed = (event: PointerEvent) => {
      const hit = event.target instanceof Element ? event.target.closest('select, label') : null
      pointed = hit instanceof HTMLLabelElement ? hit.control : hit
    }
    const typed = (event: KeyboardEvent) => {
      if (event.key === 'Tab') pointed = null
      if (writesText({ key: event.key, ctrlKey: event.ctrlKey, altKey: event.altKey, metaKey: event.metaKey,
        altGraph: event.getModifierState('AltGraph'), composing: event.isComposing || event.keyCode === 229, taken: event.defaultPrevented }))
        freeMessageBox(pointed)?.focus()
    }
    const pasted = (event: ClipboardEvent) => {
      const box = event.defaultPrevented || !event.clipboardData ? null : freeMessageBox(pointed)
      if (!box) return
      event.preventDefault()
      box.focus()
      // The box decides about files itself, as for a paste into it; only text is left to insert, so that Undo knows it.
      const again = new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: event.clipboardData })
      if (box.dispatchEvent(again)) document.execCommand('insertText', false, event.clipboardData!.getData('text/plain'))
    }
    window.addEventListener('pointerdown', pressed, true)
    window.addEventListener('keydown', typed)
    window.addEventListener('paste', pasted)
    return () => {
      window.removeEventListener('pointerdown', pressed, true)
      window.removeEventListener('keydown', typed)
      window.removeEventListener('paste', pasted)
    }
  }, [enabled])
}
