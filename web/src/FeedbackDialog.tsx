// The Feedback button and its dialog (docs/design/feedback.md section 3). The provider owns the draft for the page session:
// closing the dialog keeps it, sending or an explicit Discard clears it, and signing out drops it with the App. It also
// owns an Administrator's count of feedback awaiting review, polled while the page is visible, for the Settings badges.
import { createContext, useCallback, useContext, useEffect, useId, useMemo, useRef, useState, type ClipboardEvent, type DragEvent, type ReactNode } from 'react'
import { ApiError, api, createRequestId, failureText } from './appApi.ts'
import { ConfirmButton, Dialog } from './AppPrimitives.tsx'
import { useSessionDraft } from './DiscardChangesDialog.tsx'
import {
  admitScreenshots, decodeFeedbackAdminSummary, decodeFeedbackDetail, emptyFeedbackDraft, FEEDBACK_CATEGORIES, FEEDBACK_COUNT_POLL_MS,
  feedbackBytes, feedbackContext, feedbackDraftHasContent, feedbackForm, feedbackPaths, formatMegabytes, MAX_FEEDBACK_BODY, MAX_SCREENSHOTS,
  PNG_HEADER_BYTES, validateFeedbackDraft, type FeedbackContext, type FeedbackDraft, type FeedbackFieldErrors, type FeedbackScreenshot,
  type FeedbackScreenshotSource, type ScreenshotCandidate,
} from './feedback.ts'
import { Icon } from './icons.tsx'
import { pollWhileVisible } from './visiblePolling.ts'
import { rememberFocus } from './focusRestore.ts'

type FeedbackShell = Readonly<{
  open: () => void
  hasDraft: boolean
  /** Feedback awaiting an Administrator's review (the badge); null for a User or before the first read. */
  newCount: number | null
  refreshNewCount: () => void
  /** How many submissions this page sent: a list of the account's own feedback rereads when it changes. */
  sent: number
}>

const FeedbackShellContext = createContext<FeedbackShell | null>(null)

export const useFeedbackShell = (): FeedbackShell | null => useContext(FeedbackShellContext)

export function FeedbackProvider({ administrator, children }: { administrator: boolean; children: ReactNode }) {
  const [draft, setDraft] = useState<FeedbackDraft>(emptyFeedbackDraft)
  const [context, setContext] = useState<FeedbackContext | null>(null)
  const [newCount, setNewCount] = useState<number | null>(null)
  const refreshing = useRef<AbortController | null>(null)
  const refreshNewCount = useCallback(() => {
    if (!administrator) return
    refreshing.current?.abort()
    const controller = new AbortController()
    refreshing.current = controller
    void api<unknown>(feedbackPaths.summary, { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setNewCount(decodeFeedbackAdminSummary(value).awaitingReview) })
      // The badge is advisory: a failed read keeps the last count, and the next poll tries again.
      .catch(() => undefined)
  }, [administrator])
  useEffect(() => {
    if (!administrator) { setNewCount(null); return }
    const controller = new AbortController()
    pollWhileVisible(async () => {
      try { setNewCount(decodeFeedbackAdminSummary(await api<unknown>(feedbackPaths.summary, { signal: controller.signal })).awaitingReview) }
      catch { /* As above. */ }
    }, () => FEEDBACK_COUNT_POLL_MS, controller.signal)
    return () => { controller.abort(); refreshing.current?.abort() }
  }, [administrator])
  const open = useCallback(() => setContext(feedbackContext({
    location: window.location, navigator: window.navigator, innerWidth: window.innerWidth, innerHeight: window.innerHeight,
    devicePixelRatio: window.devicePixelRatio, colorScheme: getComputedStyle(document.documentElement).colorScheme, now: new Date(),
  })), [])
  const hasDraft = feedbackDraftHasContent(draft)
  useSessionDraft('Feedback', () => hasDraft)
  const [sent, setSent] = useState(0)
  const onSent = useCallback(() => { setSent((count) => count + 1); refreshNewCount() }, [refreshNewCount])
  const shell = useMemo(() => ({ open, hasDraft, newCount, refreshNewCount, sent }), [open, hasDraft, newCount, refreshNewCount, sent])
  return <FeedbackShellContext.Provider value={shell}>
    {children}
    {context && <FeedbackDialog context={context} draft={draft} onClose={() => setContext(null)} onSent={onSent} setDraft={setDraft} />}
  </FeedbackShellContext.Provider>
}

/** The header's right-most control. Its label hides on narrow screens; its accessible name stays. */
export function FeedbackButton() {
  const shell = useFeedbackShell()
  if (!shell) return null
  return <button aria-haspopup="dialog" aria-label={shell.hasDraft ? 'Feedback (draft saved)' : 'Feedback'} className="feedback-button"
    onClick={shell.open} title={shell.hasDraft ? 'Feedback: your draft is saved' : 'Send feedback'} type="button">
    <Icon name="feedback" />
    <span className="feedback-button-label">Feedback</span>
    {shell.hasDraft && <span aria-hidden="true" className="feedback-draft-dot" />}
  </button>
}

const clearError = (errors: FeedbackFieldErrors, field: keyof FeedbackFieldErrors): FeedbackFieldErrors => {
  const { [field]: _cleared, ...rest } = errors
  return rest
}

const nextFrame = () => new Promise<void>((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve())))

async function candidate(blob: Blob, name: string, source: FeedbackScreenshotSource): Promise<ScreenshotCandidate> {
  return { id: createRequestId(), blob, name, source, header: new Uint8Array(await blob.slice(0, PNG_HEADER_BYTES).arrayBuffer()) }
}

/** A PNG drawn onto a canvas: the CSP's img-src 'self' admits no blob: or data: image. */
function PngThumbnail({ blob, label }: { blob: Blob; label: string }) {
  const canvas = useRef<HTMLCanvasElement>(null)
  useEffect(() => {
    let cancelled = false
    void createImageBitmap(blob).then((bitmap) => {
      const element = canvas.current
      if (cancelled || !element) { bitmap.close(); return }
      const scale = Math.min(1, 240 / bitmap.width, 150 / bitmap.height)
      element.width = Math.max(1, Math.round(bitmap.width * scale))
      element.height = Math.max(1, Math.round(bitmap.height * scale))
      element.getContext('2d')?.drawImage(bitmap, 0, 0, element.width, element.height)
      bitmap.close()
    }).catch(() => undefined)
    return () => { cancelled = true }
  }, [blob])
  return <canvas aria-label={label} className="feedback-thumbnail" ref={canvas} role="img" />
}

function contextRows(context: FeedbackContext): [string, string][] {
  return [
    ['Harness version', 'Recorded by the server when you send'],
    ['Page', context.route],
    ['Browser', context.userAgent],
    ['Window', `${context.viewport.width} × ${context.viewport.height} at ${context.devicePixelRatio}× pixel ratio`],
    ['Time', context.timestamp],
    ['Theme', context.theme],
  ]
}

function FeedbackDialog({ draft, setDraft, context, onClose, onSent }: {
  draft: FeedbackDraft
  setDraft: (update: (draft: FeedbackDraft) => FeedbackDraft) => void
  context: FeedbackContext
  onClose: () => void
  onSent: () => void
}) {
  const ids = { category: useId(), body: useId(), bodyHint: useId(), screenshots: useId(), screenshotsHint: useId(), refusals: useId(), file: useId() }
  const [errors, setErrors] = useState<FeedbackFieldErrors>({})
  const [refusals, setRefusals] = useState<string[]>([])
  const [failure, setFailure] = useState<string | null>(null)
  const [busy, setBusy] = useState<'adding' | 'capturing' | 'sending' | null>(null)
  const operating = useRef(false)
  const [announcement, setAnnouncement] = useState('')
  const [sent, setSent] = useState<'confirmed' | 'unreadable' | null>(null)
  const anchor = useRef<HTMLDivElement>(null)
  const fileInput = useRef<HTMLInputElement>(null)
  const addFilesButton = useRef<HTMLButtonElement>(null)
  const update = (change: Partial<FeedbackDraft>) => setDraft((current) => ({ ...current, ...change }))
  const begin = (operation: Exclude<typeof busy, null>) => {
    if (operating.current) return false
    operating.current = true
    setBusy(operation)
    return true
  }
  const end = () => {
    operating.current = false
    setBusy(null)
  }
  const close = () => { if (!operating.current) onClose() }

  async function appendScreenshots(blobs: { blob: Blob; name: string; source: FeedbackScreenshotSource }[]) {
    let screenshots: readonly FeedbackScreenshot[] = draft.screenshots
    const refusals: string[] = []
    // Each read only needs the PNG header. Limit concurrent reads even when the picker supplies a large batch.
    for (let index = 0; index < blobs.length; index += MAX_SCREENSHOTS) {
      const candidates = await Promise.all(blobs.slice(index, index + MAX_SCREENSHOTS).map((item) => candidate(item.blob, item.name, item.source)))
      const result = admitScreenshots(screenshots, candidates)
      screenshots = result.screenshots
      refusals.push(...result.refusals)
    }
    setDraft((current) => ({ ...current, screenshots }))
    setRefusals(refusals)
    setErrors((current) => clearError(current, 'screenshots'))
    const added = screenshots.length - draft.screenshots.length
    if (added > 0) setAnnouncement(`${added === 1 ? 'Screenshot' : `${added} screenshots`} added.`)
  }

  async function add(blobs: Parameters<typeof appendScreenshots>[0]) {
    if (blobs.length === 0 || !begin('adding')) return
    setFailure(null)
    try {
      await appendScreenshots(blobs)
    } catch (error) {
      setFailure(failureText(error, 'The screenshot files could not be read.'))
    } finally {
      end()
    }
  }

  const pasted = (event: ClipboardEvent) => {
    const files = Array.from(event.clipboardData.files).filter((file) => file.type.startsWith('image/'))
    if (files.length === 0) return
    event.preventDefault()
    void add(files.map((file, index) => ({ blob: file, name: file.name && file.name !== 'image.png' ? file.name : `Pasted image ${index + 1}`, source: 'paste' })))
  }
  const dropped = (event: DragEvent) => {
    if (event.dataTransfer.files.length === 0) return
    event.preventDefault()
    void add(Array.from(event.dataTransfer.files).map((file) => ({ blob: file, name: file.name || 'Dropped file', source: 'file' })))
  }

  async function takeScreenshot() {
    const dialog = anchor.current?.closest('dialog')
    if (!dialog || !begin('capturing')) return
    const restoreFocus = rememberFocus()
    setFailure(null)
    try {
      // The dialog and its backdrop are hidden (the class below) and left out of the rendering.
      await nextFrame()
      const { captureViewport } = await import('./feedbackCapture.ts')
      const shot = await captureViewport(dialog)
      await appendScreenshots([{ blob: shot.blob, name: `Screenshot of ${context.route}`, source: 'capture' }])
    } catch (error) {
      setFailure(failureText(error, 'The screenshot could not be taken.'))
    } finally {
      end()
      restoreFocus()
    }
  }

  async function send() {
    if (operating.current) return
    const found = validateFeedbackDraft(draft)
    setErrors(found)
    setFailure(null)
    if (Object.keys(found).length > 0) {
      // Once the errors are rendered: the first control that carries one (the fieldset itself takes no focus).
      const dialog = anchor.current?.closest('dialog')
      requestAnimationFrame(() => setTimeout(() => dialog?.querySelector<HTMLElement>('input[aria-invalid="true"], textarea[aria-invalid="true"]')?.focus(), 0))
      return
    }
    const restoreFocus = rememberFocus()
    if (!begin('sending')) return
    let created = false
    try {
      // FeedbackEndpoints returns 201 only after storing the submission. Never offer a second
      // send just because the browser could not read the body of that receipt.
      let receipt: 'confirmed' | 'unreadable' = 'confirmed'
      try {
        decodeFeedbackDetail(await api<unknown>(feedbackPaths.submit, { method: 'POST', body: feedbackForm(draft, context) },
          response => { created = response.status === 201 }))
      } catch (error) {
        if (!created) throw error
        receipt = 'unreadable'
      }
      setDraft(emptyFeedbackDraft)
      setRefusals([])
      setSent(receipt)
      onSent()
    } catch (error) {
      if (error instanceof ApiError && typeof (error.details as { field?: unknown } | null)?.field === 'string') {
        const field = (error.details as { field: string }).field
        if (field === 'category' || field === 'body' || field === 'screenshots') { setErrors({ [field]: error.message }); return }
      }
      setFailure(error instanceof ApiError ? failureText(error, 'Could not send feedback. Your draft is kept.')
        : 'The server did not confirm delivery. Your draft is kept. Check Account → Feedback before sending again.')
    } finally {
      end()
      restoreFocus()
    }
  }

  if (sent) return <Dialog className="feedback-dialog" key="sent" onClose={onClose} size="small" title="Thank you"
    footer={<button className="primary-button" data-autofocus onClick={onClose} type="button">Close</button>}>
    <p role="status">{sent === 'unreadable'
      ? 'Your feedback was saved, but the receipt could not be read. Check Account → Feedback for its status.'
      : 'Your feedback was sent. Follow its status in Account → Feedback.'}</p>
  </Dialog>

  const total = feedbackBytes(draft.screenshots)
  const bodyLength = draft.body.trim().length
  const describedBy = (...values: (string | false | undefined)[]) => values.filter(Boolean).join(' ') || undefined
  return <Dialog busy={busy !== null} className={`feedback-dialog${busy === 'capturing' ? ' feedback-capturing' : ''}`} onClose={close} size="large"
    title="Send feedback" description="Report a problem or suggest an improvement. Administrators read every submission."
    footer={<>
      {feedbackDraftHasContent(draft) && <ConfirmButton className="danger" confirmLabel="Confirm discard draft" disabled={busy !== null}
        message="Discard this draft and its screenshots? This cannot be undone." onConfirm={() => {
          if (operating.current) return
          setDraft(emptyFeedbackDraft); setErrors({}); setRefusals([]); onClose()
        }}>
        Discard draft</ConfirmButton>}
      <button disabled={busy !== null} onClick={close} title="Close and keep the draft for later" type="button">Close</button>
      <button className="primary-button" disabled={busy !== null} onClick={() => void send()} type="button">{busy === 'sending' ? 'Sending…' : 'Send feedback'}</button>
    </>}>
    <div className="feedback-form" onDragOver={(event) => { if (event.dataTransfer.types.includes('Files')) event.preventDefault() }} onDrop={dropped}
      onPaste={pasted} ref={anchor}>
      <fieldset aria-describedby={errors.category ? `${ids.category}-error` : undefined} aria-invalid={errors.category ? true : undefined}
        className="feedback-categories" disabled={busy === 'sending'}>
        <legend>Category</legend>
        {FEEDBACK_CATEGORIES.map((category, index) => <label className="feedback-category" key={category.value}>
          <input aria-invalid={errors.category && index === 0 ? true : undefined} checked={draft.category === category.value} data-autofocus={index === 0 && draft.category === null ? '' : undefined}
            name={ids.category} onChange={() => { update({ category: category.value }); setErrors((current) => clearError(current, 'category')) }}
            type="radio" value={category.value} />
          <span><strong>{category.label}</strong><small>{category.hint}</small></span>
        </label>)}
        {errors.category && <span className="field-error" id={`${ids.category}-error`}>{errors.category}</span>}
      </fieldset>

      <label htmlFor={ids.body}>Your feedback</label>
      <textarea aria-describedby={describedBy(ids.bodyHint, errors.body && `${ids.body}-error`)} aria-invalid={errors.body ? true : undefined}
        data-autofocus={draft.category !== null ? '' : undefined} disabled={busy === 'sending'} id={ids.body} onChange={(event) => { update({ body: event.target.value }); setErrors((current) => clearError(current, 'body')) }}
        placeholder="What happened, what you expected, or what would help." rows={7} value={draft.body} />
      <small className="feedback-hint" id={ids.bodyHint}>{bodyLength.toLocaleString('en-US')} / {MAX_FEEDBACK_BODY.toLocaleString('en-US')} characters. You can paste screenshots here.</small>
      {errors.body && <span className="field-error" id={`${ids.body}-error`}>{errors.body}</span>}

      <section aria-describedby={describedBy(ids.screenshotsHint, errors.screenshots && `${ids.screenshots}-error`, refusals.length > 0 && ids.refusals)}
        aria-labelledby={ids.screenshots} className="feedback-screenshots">
        <h3 id={ids.screenshots}>Screenshots</h3>
        <small className="feedback-hint" id={ids.screenshotsHint}>PNG only, up to 1 MB each, {MAX_SCREENSHOTS} in all and 16 MB together.
          Paste, drop, choose files, or take a screenshot of Harness without this window. Now: {draft.screenshots.length} · {formatMegabytes(total)}.</small>
        <div className="feedback-screenshot-actions">
          <button className="secondary-button" disabled={busy !== null || draft.screenshots.length >= MAX_SCREENSHOTS} onClick={() => void takeScreenshot()} type="button">
            <Icon name="camera" /> {busy === 'capturing' ? 'Taking screenshot…' : 'Take screenshot'}
          </button>
          <button className="secondary-button" disabled={busy !== null || draft.screenshots.length >= MAX_SCREENSHOTS} onClick={() => fileInput.current?.click()} ref={addFilesButton} type="button">
            <Icon name="paperclip" /> Add PNG files
          </button>
          <input accept="image/png,.png" aria-label="PNG screenshots" className="visually-hidden" disabled={busy !== null} id={ids.file} multiple onChange={(event) => {
            const files = Array.from(event.target.files ?? [])
            event.target.value = ''
            void add(files.map((file) => ({ blob: file, name: file.name, source: 'file' })))
          }} ref={fileInput} tabIndex={-1} type="file" />
        </div>
        {errors.screenshots && <span className="field-error" id={`${ids.screenshots}-error`}>{errors.screenshots}</span>}
        {refusals.length > 0 && <ul className="feedback-refusals" id={ids.refusals} role="alert">{refusals.map((text, index) => <li key={index}>{text}</li>)}</ul>}
        {draft.screenshots.length > 0 && <ol className="feedback-screenshot-list">
          {draft.screenshots.map((shot, index) => <li key={shot.id}>
            <PngThumbnail blob={shot.blob} label={`Screenshot ${index + 1}: ${shot.name}`} />
            <span><strong>{shot.name}</strong><small>{shot.width} × {shot.height} · {formatMegabytes(shot.blob.size)}</small></span>
            <button aria-label={`Remove screenshot ${index + 1}`} className="icon-button" disabled={busy !== null}
              onClick={() => {
                // The removed row takes its button along: focus goes to the control that adds the next one.
                const restoreFocus = rememberFocus(() => addFilesButton.current)
                setDraft((current) => ({ ...current, screenshots: current.screenshots.filter((item) => item.id !== shot.id) }))
                setAnnouncement(`Screenshot ${index + 1} removed.`)
                restoreFocus()
              }}
              type="button"><Icon name="close" /></button>
          </li>)}
        </ol>}
      </section>

      <section className="feedback-context">
        <label className="checkbox-label"><input checked={draft.includeContext} disabled={busy === 'sending'} onChange={(event) => update({ includeContext: event.target.checked })} type="checkbox" />
          <span>Include diagnostic details<small className="muted">Helps reproduce a problem. Nothing else about your work is sent.</small></span></label>
        <details>
          <summary>What is included</summary>
          <dl>{contextRows(context).map(([term, value]) => <div key={term}><dt>{term}</dt><dd>{value}</dd></div>)}</dl>
        </details>
      </section>
      {failure && <p className="error" role="alert">{failure}</p>}
      <span aria-live="polite" className="visually-hidden" role="status">{announcement}</span>
    </div>
  </Dialog>
}
