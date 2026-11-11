import { useEffect } from 'react'
import { viewRouteHash } from './viewRoute.ts'

// An Account panel opened from elsewhere: MCP servers, where a per-account server says it needs the account's own sign-in
// (the conversation's MCP panel, Settings → MCP servers), and Rules, from a coding project's settings for an account
// without Settings. The view changes through its hash route, as Back and Forward do; the panel is asked for here, once,
// and taken by the Account view when it is shown.

const REQUEST = 'harness:account-panel'

/** The Account panels another view can open. */
export type RequestedAccountPanel = 'mcp' | 'rules'

let requested: RequestedAccountPanel | null = null

/** Shows one Account panel. */
export function openAccountPanel(panel: RequestedAccountPanel): void {
  requested = panel
  const hash = viewRouteHash('account')
  if (window.location.hash !== hash) {
    window.history.pushState(null, '', window.location.pathname + window.location.search + hash)
    window.dispatchEvent(new PopStateEvent('popstate'))
  }
  window.dispatchEvent(new Event(REQUEST))
}

/** Shows Account → MCP servers. */
export function openAccountMcpServers(): void {
  openAccountPanel('mcp')
}

/** In the Account view: selects the panel that was asked for, also before the view first mounted. */
export function useAccountPanelRequest(select: (panel: RequestedAccountPanel) => void): void {
  useEffect(() => {
    const take = () => {
      if (requested === null) return
      const panel = requested
      requested = null
      select(panel)
    }
    take()
    window.addEventListener(REQUEST, take)
    return () => window.removeEventListener(REQUEST, take)
    // select is the view's own stable setter.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])
}
