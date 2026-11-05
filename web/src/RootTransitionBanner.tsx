// Spec 10.3: while a root is being replaced, the one thing that cannot be automatic is named here for
// a year or more: browsers and phones without a companion need the new root by hand.
import { useEffect, useState } from 'react'
import { useAccountSession } from './AccountSessionContext.ts'
import { api } from './appApi.ts'
import { CLIENT_BOOTSTRAP_PATH, decodeClientBootstrap, type ClientBootstrap } from './clientBootstrap.ts'
import { rootCertificatePath } from './devices.ts'
import { transitionRootGeneration } from './httpsAutomation.ts'
import { pollWhileVisible } from './visiblePolling.ts'

// A transition's phases last months. This is a notice, not a monitor; Settings has the live status.
const POLL_MS = 60 * 60 * 1000

export function RootTransitionBanner({ request = api }: { request?: typeof api }) {
  const { session } = useAccountSession()
  const [bootstrap, setBootstrap] = useState<ClientBootstrap>(session.bootstrap)
  useEffect(() => {
    const controller = new AbortController()
    let first = true
    const refresh = async () => {
      // The session's bootstrap was read just before this mounted.
      if (first) { first = false; return }
      try {
        const next = decodeClientBootstrap(await request<unknown>(CLIENT_BOOTSTRAP_PATH, { signal: controller.signal }))
        if (!controller.signal.aborted) setBootstrap(next)
      } catch {
        // Nothing new to announce without the status: this notice must not put an error on every page of the app.
      }
    }
    pollWhileVisible(refresh, () => POLL_MS, controller.signal)
    return () => controller.abort()
  }, [request])
  const trust = bootstrap.https?.trust ?? null
  const generation = transitionRootGeneration(trust)
  if (!trust || generation === null) return null
  const blocked = trust.phase === 'blocked'
  const beforeCutover = trust.phase === 'staging' || blocked
  const fingerprint = bootstrap.https?.roots.find((root) => root.generation === generation)?.sha256 ?? null
  const { registered, onTransitionRoot } = bootstrap.devices
  return <div aria-label="Root certificate replacement" className={`root-transition-banner${blocked ? ' blocked' : ''}`} role={blocked ? 'alert' : 'status'}>
    <p>
      <strong>{beforeCutover ? 'Harness is replacing its root certificate.' : 'Harness has moved to a new root certificate.'}</strong>{' '}
      Browsers and phones without a companion need the new root by hand.{' '}
      <a download href={rootCertificatePath(generation)}>Download new root</a>
    </p>
    {blocked && <p>The replacement is blocked and the current root stays in use{trust.failure ? `: ${trust.failure}` : '. An Administrator can see why.'}</p>}
    {/* Collapsed because this stays up for a year or more, on every page. */}
    <details>
      <summary>Details and fingerprint</summary>
      <p>
        Computers with a companion follow on their own. Others keep working until the old root expires, and must trust the new one before then
        {beforeCutover && trust.rootNotAfter ? `: the current root expires on ${new Date(trust.rootNotAfter).toLocaleDateString()}.` : '.'}
        {beforeCutover && trust.transitionCutoverAt ? ` Cutover is scheduled for ${new Date(trust.transitionCutoverAt).toLocaleDateString()}.` : ''}
      </p>
      {registered > 0 && <p>{onTransitionRoot} of your {registered} registered {registered === 1 ? 'computer has' : 'computers have'} the new root.</p>}
      {fingerprint && <p>New root SHA-256 <code>{fingerprint}</code></p>}
    </details>
  </div>
}
