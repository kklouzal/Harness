import { useRef } from 'react'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'

/** A dialog that closes with its view. A confirmed link may synchronously navigate
 * through the shell before React has unmounted this dialog and its leave guard. */
export function useDialogDraft(dirty: () => boolean) {
  const { confirmDiscard, dialog, dismiss } = useDiscardConfirmation()
  const leaving = useRef(false)
  useLeaveGuard(() => !leaving.current && dirty(), dismiss)
  const leave = (proceed: () => void) => confirmDiscard(dirty(), () => {
    leaving.current = true
    try { proceed() } finally { leaving.current = false }
  })
  return { leave, confirmDiscard, dialog, dismiss }
}
