// Spec 10.3: while a root is being replaced, the one thing that cannot be automatic is named here for
// a year or more: browsers and phones without a companion need the new root by hand.
import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import type { HttpsTrustStatus } from './appTypes.ts'
import { decodeDeviceSupport, rootCertificatePath } from './devices.ts'
import { decodeHttpsAutomationStatus, transitionRootGeneration } from './httpsAutomation.ts'
import { pollWhileVisible } from './visiblePolling.ts'

// A transition's phases last months. This is a notice, not a monitor; Settings has the live status.
const POLL_MS = 60 * 60 * 1000

export function RootTransitionBanner({ request = api }: { request?: typeof api }) {
  const [trust, setTrust] = useState<HttpsTrustStatus | null>(null)
  const [fingerprints, setFingerprints] = useState<ReadonlyArray<{ generation: number; sha256: string }>>([])
  useEffect(() => {
    const controller = new AbortController()
    const refresh = async () => {
      try {
        const status = decodeHttpsAutomationStatus(await request<unknown>('/api/https', { signal: controller.signal }))
        if (controller.signal.aborted) return
        setTrust(status.trust ?? null)
        if (transitionRootGeneration(status.trust) === null) return
        const support = decodeDeviceSupport(await request<unknown>('/api/devices/support', { signal: controller.signal }))
        if (!controller.signal.aborted) setFingerprints(support.roots)
      } catch {
        // Nothing to announce without the status. Settings reports the same read's failure where
        // it can be acted on; this notice must not put an error on every page of the app.
      }
    }
    pollWhileVisible(refresh, () => POLL_MS, controller.signal)
    return () => controller.abort()
  }, [request])
  const generation = transitionRootGeneration(trust)
  if (!trust || generation === null) return null
  const blocked = trust.phase === 'blocked'
  const beforeCutover = trust.phase === 'staging' || blocked
  const fingerprint = fingerprints.find((root) => root.generation === generation)?.sha256 ?? null
  return <div aria-label="Root certificate replacement" className={`root-transition-banner${blocked ? ' blocked' : ''}`} role={blocked ? 'alert' : 'status'}>
    <p>
      <strong>{beforeCutover ? 'Harness is replacing its root certificate.' : 'Harness has moved to a new root certificate.'}</strong>{' '}
      Browsers and phones without a companion need the new root by hand.{' '}
      <a download href={rootCertificatePath(generation)}>Download new root</a>
    </p>
    {blocked && <p>The replacement is blocked and the current root stays in use: {trust.failure ?? 'the reason was not reported.'}</p>}
    {/* Collapsed because this stays up for a year or more, on every page. */}
    <details>
      <summary>Details and fingerprint</summary>
      <p>
        Computers with a companion follow on their own. Others keep working until the old root expires, and must trust the new one before then
        {beforeCutover && trust.rootNotAfter ? `: the current root expires on ${new Date(trust.rootNotAfter).toLocaleDateString()}.` : '.'}
        {beforeCutover && trust.transitionCutoverAt ? ` Cutover is scheduled for ${new Date(trust.transitionCutoverAt).toLocaleDateString()}.` : ''}
      </p>
      {fingerprint && <p>New root SHA-256 <code>{fingerprint}</code></p>}
    </details>
  </div>
}
