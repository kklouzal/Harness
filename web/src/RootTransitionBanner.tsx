// Spec 10.3: while a root is being replaced, the one thing that cannot be automatic is named here for
// a year or more: browsers and phones without a companion need the new root by hand.
import { useEffect, useRef, useState } from 'react'
import { useAccountSession } from './AccountSessionContext.ts'
import { api } from './appApi.ts'
import { CLIENT_BOOTSTRAP_PATH, decodeClientBootstrap, type ClientBootstrap } from './clientBootstrap.ts'
import { rootCertificatePath, transitionRootGeneration } from './httpsAutomation.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { rememberFocus } from './focusRestore.ts'
import { formatDate } from './dateTime.ts'

// A transition's phases last months. This is a notice, not a monitor; Settings has the live status.
const POLL_MS = 60 * 60 * 1000

export function RootTransitionBanner({ request = api }: { request?: typeof api }) {
  const { session } = useAccountSession()
  // Null remembers only that a transition was announced. Never carry an old
  // download, fingerprint or administrative diagnostic across a failed refresh.
  const [bootstrap, setBootstrap] = useState<ClientBootstrap | null>(session.bootstrap)
  const poll = useRef<ReturnType<typeof pollWhileVisible> | null>(null)
  const [checking, setChecking] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    let first = true
    const refresh = async () => {
      // The session's bootstrap was read just before this mounted.
      if (first) { first = false; return }
      let next: ClientBootstrap | null = null
      try {
        next = decodeClientBootstrap(await request<unknown>(CLIENT_BOOTSTRAP_PATH, { signal: controller.signal, timeoutMilliseconds: 60_000 }))
      } catch {
        // A failed read and a successful bootstrap without HTTPS facts both
        // leave the transition unknown. A normal stable installation stays quiet.
      }
      if (controller.signal.aborted) return
      if (next?.instanceId === session.bootstrap.instanceId && next.https?.trust) setBootstrap(next)
      else setBootstrap(current => current?.https?.trust && current.https.trust.phase !== 'stable' ? null : current)
    }
    poll.current = pollWhileVisible(refresh, () => POLL_MS, controller.signal)
    return () => { poll.current = null; controller.abort() }
  }, [request, session.bootstrap.instanceId])
  const retry = async () => {
    const restoreFocus = rememberFocus(() => document.getElementById('workspace'))
    setChecking(true)
    try { await poll.current?.refreshNow() }
    finally { setChecking(false); restoreFocus() }
  }
  const checkAgain = <button className="link-button" disabled={checking} onClick={() => void retry()} type="button">
    {checking ? 'Checking…' : 'Check certificate status'}
  </button>
  if (!bootstrap) return <div aria-label="Root certificate replacement" className="root-transition-banner" role="status">
    <p>Harness previously reported a root certificate change. Its status is unavailable. Check again before installing a certificate. {checkAgain}</p>
  </div>
  const trust = bootstrap.https?.trust ?? null
  const generation = transitionRootGeneration(trust)
  if (!trust || trust.phase === 'stable') return null
  const blocked = trust.phase === 'blocked'
  const beforeCutover = trust.phase === 'staging' || blocked
  const fingerprint = bootstrap.https?.roots.find((root) => root.generation === generation)?.sha256
  const canDownload = generation !== null && trust.downloadableGenerations.includes(generation)
    && (beforeCutover ? generation > trust.generation : generation === trust.generation)
    && fingerprint && /^[a-f0-9]{64}$/i.test(fingerprint)
  const failure = session.user.role === 'Administrator' ? trust.failure : null
  const { registered, onTransitionRoot } = bootstrap.devices
  return <div aria-label="Root certificate replacement" className={`root-transition-banner${blocked ? ' blocked' : ''}`} role={blocked ? 'alert' : 'status'}>
    <p>
      <strong>{beforeCutover ? 'Harness is replacing its root certificate.' : 'Harness has moved to a new root certificate.'}</strong>{' '}
      Browsers and phones without a companion need the new root by hand.{' '}
      {canDownload
        ? <a download href={rootCertificatePath(generation)}>Download new root</a>
        : <>The new root and its fingerprint are not available together yet. {checkAgain}</>}
    </p>
    {blocked && <p>The replacement is blocked and the current root stays in use{failure ? `: ${failure}` : '. An Administrator can see why.'}</p>}
    {/* Collapsed because this stays up for a year or more, on every page. */}
    <details>
      <summary>Details and fingerprint</summary>
      <p>
        Computers with a companion follow on their own. Others keep working until the old root expires, and must trust the new one before then
        {beforeCutover && trust.rootNotAfter ? `: the current root expires on ${formatDate(trust.rootNotAfter)}.` : '.'}
        {beforeCutover && trust.transitionCutoverAt ? ` Cutover is scheduled for ${formatDate(trust.transitionCutoverAt)}.` : ''}
      </p>
      {registered > 0 && <p>{onTransitionRoot} of your {registered} registered {registered === 1 ? 'computer has' : 'computers have'} the new root.</p>}
      {canDownload && <p>New root SHA-256 <code>{fingerprint}</code></p>}
    </details>
  </div>
}
