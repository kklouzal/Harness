import { createContext, useContext, useEffect, useState, type ReactNode } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { useStableCallback } from './workspaceControls.ts'

/**
 * Asks before a switch would discard an unsaved draft. `confirmDiscard(dirty, proceed)` runs `proceed`
 * at once for a clean draft; for a dirty one it shows "Discard unsaved changes?", and only Discard
 * runs it. Keep editing (also Escape and the backdrop) leaves the selection and the draft as they were.
 * Render `dialog` once in the owner.
 */
export function useDiscardConfirmation(): { confirmDiscard: (dirty: boolean, proceed: () => void) => void; dialog: ReactNode } {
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
  return { confirmDiscard, dialog }
}

/** How a form tells the shell that leaving its view would drop an unsaved draft: `register(probe)` returns its removal. */
export const LeaveGuardContext = createContext<((probe: () => boolean) => () => void) | null>(null)

/**
 * For a form that is unmounted when its top-level view is left (Devices' SSH host form, Account's profile forms):
 * while it is mounted the shell asks "Discard unsaved changes?" before any change of view if `atRisk()` is true.
 * A form whose owner stays mounted keeps its draft and needs none. Outside the App (a standalone view) it does nothing.
 */
export function useLeaveGuard(atRisk: () => boolean): void {
  const register = useContext(LeaveGuardContext)
  const probe = useStableCallback(atRisk)
  useEffect(() => register?.(probe), [register, probe])
}
