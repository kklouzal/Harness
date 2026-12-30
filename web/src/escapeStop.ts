import { useEffect } from 'react'
import { useStableCallback } from './workspaceControls.ts'

// Escape stops the agent while Chat is shown. Escape already closes dialogs, menus, pickers and panels, ends an edit and
// belongs to programs in a terminal, so it stops a run only when none of these can have been meant: a run stopped by
// mistake costs work, a second press costs nothing.

export type EscapePress = {
  /** Held down, with a modifier key, part of text composition, or already used by something on the page. */
  taken: boolean
  /** Where the keyboard was: a terminal, the message box, any other field, or none of them. */
  focus: 'terminal' | 'message' | 'field' | 'page'
  /** A dialog, menu, picker, sheet, armed Confirm, status panel or full-screen picture was open, with or without focus. */
  somethingOpen: boolean
  /** A sent or queued message is being edited in the message box. */
  editingMessage: boolean
  /** Milliseconds since an earlier Escape closed something, and since one stopped a run. */
  sinceClosed: number
  sinceStopped: number
  /** The subagent shown in place of the conversation, if any, and whether it has a run to stop. */
  subagent: 'running' | 'idle' | null
  /** The conversation has a queued or running response. */
  running: boolean
}

export type EscapeAction = 'none' | 'cancel-edit' | 'stop-subagent' | 'stop'

/** After closing something, a second press of the same movement is not a Stop. */
export const ESCAPE_CLOSED_MS = 600
/** After a Stop the next queued message starts: a double press must not stop that one too. */
export const ESCAPE_STOPPED_MS = 1_000

/** What one press of Escape does; the first rule that matches decides. */
export function escapeAction(press: EscapePress): EscapeAction {
  if (press.taken || press.focus === 'terminal' || press.somethingOpen || press.focus === 'field') return 'none'
  if (press.editingMessage) return 'cancel-edit'
  if (press.sinceClosed < ESCAPE_CLOSED_MS || press.sinceStopped < ESCAPE_STOPPED_MS) return 'none'
  // A shown subagent never hands the key on: the main run is not what the person is looking at.
  if (press.subagent !== null) return press.subagent === 'running' ? 'stop-subagent' : 'none'
  return press.running ? 'stop' : 'none'
}

/** Dialogs, menus, panels and forms that wait for the person until Escape closes them. Parts that stay in the page while closed are hidden. */
const panels = [
  'dialog[open]', '[role="dialog"]', '[role="menu"]', '[role="listbox"]', '.confirm-action[data-armed]', '.system-status[open]',
  '.primary-navigation.open', '.pr-popover', '.device-confirmation-folders', '.goal-bar-form',
].join(', ')

const openAny = (selector: string) => document.fullscreenElement !== null
  || [...document.querySelectorAll(selector)].some((element) => element.getClientRects().length > 0)

/** Whether one of them, or a full-screen picture, is open, with or without the focus. */
export const panelOpen = () => openAny(panels)
/** What Escape closes or leaves, wherever the focus is: search results as well, which lie beside the conversation. */
const somethingOpen = () => openAny(`${panels}, .conversation-search [role="group"]`)

function focusedPlace(): EscapePress['focus'] {
  const focused = document.activeElement
  if (!focused) return 'page'
  if (focused.closest('.xterm')) return 'terminal'
  if (focused.id === 'message') return 'message'
  // A checkbox keeps the focus after a click, but Escape means nothing to it.
  return focused.matches('input:not([type="checkbox"], [type="radio"]), textarea, select, [contenteditable]:not([contenteditable="false"])') ? 'field' : 'page'
}

/**
 * Listens for Escape while `enabled`. What is open and focused is noted before any other handler sees the key, because
 * those handlers close it; the decision follows once they have run, and not at all when one of them kept the key.
 */
export function useEscapeStop(enabled: boolean, situation: () => Pick<EscapePress, 'editingMessage' | 'subagent' | 'running'>,
  act: (action: Exclude<EscapeAction, 'none'>) => void): void {
  const read = useStableCallback(situation)
  const run = useStableCallback(act)
  useEffect(() => {
    if (!enabled) return
    let closedAt = Number.NEGATIVE_INFINITY
    let stoppedAt = Number.NEGATIVE_INFINITY
    let press: { at: number; open: boolean; focus: EscapePress['focus']; closedBefore: number } | null = null
    const before = (event: KeyboardEvent) => {
      press = null
      if (event.key !== 'Escape') return
      press = { at: performance.now(), open: somethingOpen(), focus: focusedPlace(), closedBefore: closedAt }
      // Until the key arrives unused below, something took it.
      if (!event.repeat) closedAt = press.at
    }
    const after = (event: KeyboardEvent) => {
      const current = press
      press = null
      if (event.key !== 'Escape' || !current) return
      if (!current.open && !event.defaultPrevented) closedAt = current.closedBefore
      const action = escapeAction({
        ...read(), focus: current.focus, somethingOpen: current.open,
        taken: event.repeat || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey || event.isComposing || event.keyCode === 229
          || event.defaultPrevented,
        sinceClosed: current.at - current.closedBefore, sinceStopped: current.at - stoppedAt,
      })
      if (action === 'none') return
      event.preventDefault()
      if (action === 'cancel-edit') closedAt = current.at
      else stoppedAt = current.at
      run(action)
    }
    // Leaving full screen: some browsers deliver no key for it.
    const leftFullScreen = () => { if (document.fullscreenElement === null) closedAt = performance.now() }
    window.addEventListener('keydown', before, true)
    window.addEventListener('keydown', after)
    document.addEventListener('fullscreenchange', leftFullScreen)
    return () => {
      window.removeEventListener('keydown', before, true)
      window.removeEventListener('keydown', after)
      document.removeEventListener('fullscreenchange', leftFullScreen)
    }
  }, [enabled, read, run])
}
