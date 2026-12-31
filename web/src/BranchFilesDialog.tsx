import { useState } from 'react'
import { Dialog } from './AppPrimitives.tsx'

/** A branch cannot have exactly the files of its point: said before anything is created, and the person may go on. */
export function BranchFilesDialog({ reason, branch, close }: {
  reason: string
  /** Null once the branch is open, else why there is none. */
  branch: () => Promise<string | null>
  close: () => void
}) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function goOn() {
    setBusy(true)
    setError(null)
    const refusal = await branch()
    setBusy(false)
    if (refusal === null) close()
    else setError(refusal)
  }
  return <Dialog busy={busy} onClose={close} size="small" title="Branch without all the files?"
    footer={<>
      <button className="secondary-button" data-autofocus disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy} onClick={() => void goOn()} type="button">{busy ? 'Branching…' : 'Branch anyway'}</button>
    </>}>
    <p>{reason}</p>
    <p className="muted">Nothing has been created yet. This conversation and its files stay as they are either way.</p>
    {error && <p className="error" role="alert">{error}</p>}
  </Dialog>
}
