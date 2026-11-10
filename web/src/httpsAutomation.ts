import type { HttpsAutomationStatus, HttpsTrustStatus } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

const invalidStatus = 'HTTPS returned invalid configuration/status metadata. Refresh status; do not repeat a configuration change automatically.'
const nullableText = (text: unknown) => text === null || typeof text === 'string'
const nullableDate = (date: unknown) => date === null || typeof date === 'string' && Number.isFinite(Date.parse(date))

function validateCompanion(value: unknown): void {
  // Null when this deployment has no managed HTTPS at all.
  if (value === undefined || value === null) return
  if (!isRecord(value) || !['hostname', 'previousHostname', 'url', 'message', 'externalAddress'].every((field) => nullableText(value[field]))
      || !['disabled', 'provisioning', 'ready'].includes(value.state as string)
      || !nullableDate(value.notAfter) || !nullableDate(value.deviceCaNotAfter)
      || typeof value.deviceCaReady !== 'boolean' || typeof value.proxyCertificateStale !== 'boolean')
    throw new Error(invalidStatus)
}

function validateTrust(value: unknown): void {
  if (value === undefined || value === null) return
  const generation = (item: unknown) => Number.isSafeInteger(item) && (item as number) >= 0
  if (!isRecord(value) || !generation(value.generation)
      || !['stable', 'staging', 'cutover', 'cleanup', 'blocked'].includes(value.phase as string)
      || !(value.transitionGeneration === null || generation(value.transitionGeneration))
      || !['transitionStartedAt', 'transitionCutoverAt', 'rotatorLastRunAt', 'rootNotAfter'].every((field) => nullableDate(value[field]))
      || !nullableText(value.failure) || !nullableText(value.rotatorFailure) || typeof value.rootExpiryWarning !== 'boolean'
      || !Array.isArray(value.downloadableGenerations) || !value.downloadableGenerations.every(generation))
    throw new Error(invalidStatus)
}

export function decodeHttpsAutomationStatus(value: unknown): HttpsAutomationStatus {
  if (!isRecord(value) || typeof value.supported !== 'boolean' || typeof value.configured !== 'boolean'
      || !['unavailable', 'disabled', 'provisioning', 'ready'].includes(value.state as string)
      || !['hostname', 'message', 'httpsUrl', 'externalAddress'].every((field) => nullableText(value[field]))
      || !['notBefore', 'notAfter', 'renewAt', 'caNotAfter'].every((field) => nullableDate(value[field]))
      || typeof value.caCertificateAvailable !== 'boolean'
      || !Number.isSafeInteger(value.certificateDurationDays) || (value.certificateDurationDays as number) <= 0
      || (value.certificateDurationDays as number) > 2_147_483_647
      || !Number.isSafeInteger(value.certificateRenewBeforeDays) || (value.certificateRenewBeforeDays as number) <= 0
      || (value.certificateRenewBeforeDays as number) >= (value.certificateDurationDays as number))
    throw new Error(invalidStatus)
  if (typeof value.hostname === 'string' && (value.hostname.length === 0 || value.hostname.length > 253)
      || value.configured !== (value.hostname !== null)
      || value.state === 'ready' && (!value.supported || !value.configured || value.httpsUrl === null))
    throw new Error('HTTPS returned inconsistent configuration/status metadata. Refresh status; do not repeat a configuration change automatically.')
  validateCompanion(value.companion)
  validateTrust(value.trust)
  return value as HttpsAutomationStatus
}

/** The `PUT /api/https` body. The companion field is sent only when it changes: omitted keeps it,
 * and null clears it, which leaves existing devices unreachable. */
export function httpsConfigurationBody(
  hostname: string,
  companionInput: string,
  status: HttpsAutomationStatus | null,
): { hostname: string; companionHostname?: string | null } {
  const companion = companionInput.trim()
  const saved = status?.companion?.hostname ?? null
  if (companion === (saved ?? '')) return { hostname }
  return { hostname, companionHostname: companion || null }
}

export const trustPhaseLabels: Record<HttpsTrustStatus['phase'], string> = {
  stable: 'Stable',
  staging: 'Replacing the root: staging',
  cutover: 'Replacing the root: cut over',
  cleanup: 'Replacing the root: cleaning up',
  blocked: 'Replacing the root: blocked',
}

/** A root generation's certificate download (`GET /api/https/ca-certificate`). */
export const rootCertificatePath = (generation: number): string => sessionResourceUrl(`/api/https/ca-certificate?generation=${generation}`)

/** The new root's generation while a transition is under way, or null when there is none. */
export function transitionRootGeneration(trust: Pick<HttpsTrustStatus, 'phase' | 'transitionGeneration' | 'downloadableGenerations'> | null | undefined): number | null {
  if (!trust || trust.phase === 'stable') return null
  const newest = trust.downloadableGenerations.length > 0 ? Math.max(...trust.downloadableGenerations) : null
  return trust.transitionGeneration ?? newest
}
