// What a browser fixture with no devices serves for the routes the App reads on every page since the
// companion: the shapes of docs/api.md (#nodes and GET /api/https), for a Harness with nothing enrolled
// and HTTPS not managed. A fixture that tests these features serves its own.
const harnessNode = {
  id: null, kind: 'harness', label: 'Harness', state: 'active', online: true, agentStopped: false, updating: false, removed: false,
  lastSeenAt: null, platform: null, capabilities: [], desktop: null,
}

const unmanagedHttps = {
  supported: false, configured: false, hostname: null, state: 'unavailable', message: null, httpsUrl: null, externalAddress: null,
  notBefore: null, notAfter: null, renewAt: null, caCertificateAvailable: false, caNotAfter: null,
  certificateDurationDays: 825, certificateRenewBeforeDays: 95, companion: null, trust: null,
}

/** The response body for one of these reads, or null when `pathname` is none of them. */
export function companionFixtureBody(pathname, method = 'GET') {
  if (method !== 'GET') return null
  if (pathname === '/api/nodes') return { nodes: [harnessNode], hasActiveDevice: false }
  if (pathname === '/api/https') return unmanagedHttps
  const selection = /^\/api\/conversations\/([^/]+)\/node-selection$/.exec(pathname)
  return selection && {
    conversationId: decodeURIComponent(selection[1]), source: 'web', editable: true, reason: null, hidden: true, scope: 'any_device',
    nodeId: null, node: harnessNode, options: [harnessNode],
  }
}
