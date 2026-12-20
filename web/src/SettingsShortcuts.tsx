import { focusableByScript } from './focusRestore.ts'

/** Stay in the current form and move both the reading position and keyboard focus.
 * Hash links would instead change the workspace route. */
export function SettingsShortcuts({ targets }: { targets: Record<string, string> }) {
  const jump = (id: string) => {
    const target = document.getElementById(id)
    if (!target) return
    if (target.tagName === 'SUMMARY' && target.parentElement instanceof HTMLDetailsElement) {
      target.parentElement.open = true
      target.focus({ preventScroll: true })
    } else focusableByScript(target)?.focus({ preventScroll: true })
    target.scrollIntoView({ block: 'start' })
  }
  return <nav className="settings-shortcuts" aria-label="On this page">
    {Object.entries(targets).map(([id, label]) =>
      <button aria-label={`Jump to ${label}`} key={id} onClick={() => jump(id)} type="button">{label}<span aria-hidden="true">↓</span></button>)}
  </nav>
}
