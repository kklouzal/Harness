/** Writes text to the clipboard; false when the browser refuses. Outside a secure context (plain HTTP on a LAN
 * address) the asynchronous clipboard is absent, so the selection-based command is tried. */
export async function copyText(text: string, environment: { clipboard?: Pick<Clipboard, 'writeText'> | undefined; document?: Document | undefined } = {
  clipboard: globalThis.navigator?.clipboard, document: globalThis.document,
}): Promise<boolean> {
  try {
    if (environment.clipboard) { await environment.clipboard.writeText(text); return true }
  } catch { /* fall through to the selection-based copy */ }
  const page = environment.document
  if (!page) return false
  const holder = page.createElement('textarea')
  holder.value = text
  holder.setAttribute('readonly', '')
  holder.style.position = 'fixed'
  holder.style.opacity = '0'
  page.body.appendChild(holder)
  const previous = page.activeElement
  try {
    holder.select()
    return page.execCommand('copy')
  } catch {
    return false
  } finally {
    holder.remove()
    if (previous && 'focus' in previous) (previous as HTMLElement).focus()
  }
}

