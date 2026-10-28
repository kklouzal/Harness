import { useState, type ReactNode } from 'react'
import { Dialog } from './AppPrimitives.tsx'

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
