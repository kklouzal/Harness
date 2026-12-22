import { createContext, useCallback, useContext, useEffect, useState, type ReactNode } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { useStableCallback } from './workspaceControls.ts'

/**
 * Asks before a switch would discard an unsaved draft. `confirmDiscard(dirty, proceed)` runs `proceed`
 * at once for a clean draft; for a dirty one it shows "Discard unsaved changes?", and only Discard
 * runs it. Keep editing (also Escape and the backdrop) leaves the selection and the draft as they were.
 * Render `dialog` once in the owner. `dismiss` withdraws an open question without an answer, as Keep editing would.
 */
export function useDiscardConfirmation(): { confirmDiscard: (dirty: boolean, proceed: () => void) => void; dialog: ReactNode; dismiss: () => void } {
  const [pending, setPending] = useState<{ proceed: () => void } | null>(null)
  function confirmDiscard(dirty: boolean, proceed: () => void) {
    if (dirty) setPending({ proceed })
    else proceed()
  }
  const dialog = pending && <Dialog onClose={() => setPending(null)} size="small" title="Discard unsaved changes?"
    description="Your changes have not been saved. Discarding them cannot be undone."
    footer={<>
      <button data-autofocus onClick={() => setPending(null)} type="button">Keep editing</button>
      <button className="danger-button" onClick={() => { setPending(null); pending.proceed() }} type="button">Discard</button>
    </>}>
    {null}
  </Dialog>
  const dismiss = useCallback(() => setPending(null), [])
  return { confirmDiscard, dialog, dismiss }
}

/** How a form tells the shell that leaving its view would drop an unsaved draft: `register(probe)` returns its removal. */
export const LeaveGuardContext = createContext<((probe: () => boolean) => () => void) | null>(null)

/** These editors survive a workspace switch. Only ending this session would lose their work.
 * A probe returns the location of an edit, never the contents of a field. */
export const SessionDraftContext = createContext<((probe: () => string | null) => () => void) | null>(null)

export function useSessionDraft(location: string, dirty: () => boolean): void {
  const register = useContext(SessionDraftContext)
  const probe = useStableCallback(() => dirty() ? location : null)
  useEffect(() => register?.(probe), [register, probe])
}

/**
 * For a form that is unmounted when its top-level view is left (Devices' SSH host form, Account's profile forms):
 * while it is mounted the shell asks "Discard unsaved changes?" before any change of view if `atRisk()` is true.
 * A form whose owner stays mounted keeps its draft and needs none. Outside the App (a standalone view) it does nothing.
 *
 * A view that also asks about its own pane switches passes that question's `dismiss` as `superseded`: the shell's
 * question about leaving replaces one still open in the view, so there is never a second question under the first.
 */
export function useLeaveGuard(atRisk: () => boolean, superseded?: () => void): void {
  const register = useContext(LeaveGuardContext)
  const probe = useStableCallback(() => {
    if (!atRisk()) return false
    superseded?.()
    return true
  })
  useEffect(() => register?.(probe), [register, probe])
}
