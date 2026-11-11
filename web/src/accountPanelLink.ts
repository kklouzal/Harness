import { useEffect, useRef } from 'react'
import { viewRouteHash } from './viewRoute.ts'

// A panel of the Account view, opened from elsewhere: MCP servers from where a per-account server says it needs the
// account's own sign-in (the conversation's MCP panel, Settings → MCP servers), Providers from Chat's first-run hint
// (choose a provider, or sign in to Codex or Claude Code), and Rules from a coding project's settings for an account
// without Settings. The view changes through its hash route, as Back and Forward
// do; the panel is asked for here, once, and taken by the Account view when it is shown.

/** The Account panels another view links to. */
export type LinkedAccountPanel = 'mcp' | 'providers' | 'rules'

const REQUEST = 'harness:account-panel'
let requested: LinkedAccountPanel | null = null

/** Shows Account with the given panel. */
export function openAccountPanel(panel: LinkedAccountPanel): void {
  requested = panel
  const hash = viewRouteHash('account')
  if (window.location.hash !== hash) {
    window.history.pushState(null, '', window.location.pathname + window.location.search + hash)
    window.dispatchEvent(new PopStateEvent('popstate'))
  }
  window.dispatchEvent(new Event(REQUEST))
}

/** Shows Account → MCP servers. */
export const openAccountMcpServers = (): void => openAccountPanel('mcp')

/** In the Account view: selects the panel that was asked for, also before the view first mounted. */
export function useAccountPanelRequest(select: (panel: LinkedAccountPanel) => void): void {
  // The view's current selection step, which asks before it drops typed input (a link in the header's status menu
  // can be used while Account itself is shown).
  const latest = useRef(select)
  useEffect(() => { latest.current = select })
  useEffect(() => {
    const take = () => {
      const panel = requested
      if (panel === null) return
      requested = null
      latest.current(panel)
    }
    take()
    window.addEventListener(REQUEST, take)
    return () => window.removeEventListener(REQUEST, take)
  }, [])
}
