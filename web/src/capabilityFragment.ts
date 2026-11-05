// Activation, reset and verification links carry a capability in the URL fragment (AccountLinks), which never
// reaches a server, referrer or log. It is read once and removed from the URL and history before anything
// else runs; afterwards it exists only in memory, until it is redeemed through POST.

export type CapabilityKind = 'activate' | 'reset' | 'verify-email'

/** `capability` is null when the link's form is invalid: the screen says so without sending it. */
export type CapabilityLink = Readonly<{ kind: CapabilityKind; capability: string | null }>

const capabilityRoute = /^#\/(activate|reset|verify-email)(?:\/(.*))?$/s
const validCapability = /^[A-Za-z0-9._~-]{1,4096}$/

export function parseCapabilityFragment(hash: string): CapabilityLink | null {
  const match = capabilityRoute.exec(hash)
  if (!match) return null
  const capability = match[2] ?? ''
  return { kind: match[1] as CapabilityKind, capability: validCapability.test(capability) ? capability : null }
}

type LocationAndHistory = {
  location: Pick<Location, 'hash' | 'pathname' | 'search'>
  history: Pick<History, 'replaceState' | 'state'>
}

/** Takes a capability out of the address bar and this history entry, returning it. */
export function captureCapabilityFragment({ location, history }: LocationAndHistory): CapabilityLink | null {
  const link = parseCapabilityFragment(location.hash)
  if (link) history.replaceState(history.state, '', location.pathname + location.search)
  return link
}

/**
 * The upgrade entry replaces the first document a browser runs (clientUpgrade.ts). A link read before that goes back in the
 * address for that one reload, or a person's first link in that browser would land on the sign-in page with nothing said.
 */
export function restoreCapabilityFragment({ location, history }: LocationAndHistory, hash: string): void {
  history.replaceState(history.state, '', location.pathname + location.search + hash)
}
