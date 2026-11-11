import { useEffect } from 'react'
import { viewRouteHash } from './viewRoute.ts'

// Account → MCP servers, opened from where a per-account server says it needs the account's own sign-in (the
// conversation's MCP panel, Settings → MCP servers). The view changes through its hash route, as Back and Forward
// do; the panel is asked for here, once, and taken by the Account view when it is shown.

const REQUEST = 'harness:account-mcp-servers'
let requested = false

/** Shows Account → MCP servers. */
export function openAccountMcpServers(): void {
  requested = true
  const hash = viewRouteHash('account')
  if (window.location.hash !== hash) {
    window.history.pushState(null, '', window.location.pathname + window.location.search + hash)
    window.dispatchEvent(new PopStateEvent('popstate'))
  }
  window.dispatchEvent(new Event(REQUEST))
}

/** In the Account view: selects the MCP servers panel when it was asked for, also before the view first mounted. */
export function useAccountMcpServersRequest(select: () => void): void {
  useEffect(() => {
    const take = () => {
      if (!requested) return
      requested = false
      select()
    }
    take()
    window.addEventListener(REQUEST, take)
    return () => window.removeEventListener(REQUEST, take)
    // select is the view's own stable setter.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])
}
