import type { HttpsAutomationStatus } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'

export function decodeHttpsAutomationStatus(value: unknown): HttpsAutomationStatus {
  const nullableText = (text: unknown) => text === null || typeof text === 'string'
  const nullableDate = (date: unknown) => date === null || typeof date === 'string' && Number.isFinite(Date.parse(date))
  if (!isRecord(value) || typeof value.supported !== 'boolean' || typeof value.configured !== 'boolean'
      || !['unavailable', 'disabled', 'provisioning', 'ready'].includes(value.state as string)
      || !['hostname', 'message', 'httpsUrl', 'externalAddress'].every((field) => nullableText(value[field]))
      || !['notBefore', 'notAfter', 'renewAt', 'caNotAfter'].every((field) => nullableDate(value[field]))
      || typeof value.caCertificateAvailable !== 'boolean'
      || !Number.isSafeInteger(value.certificateDurationDays) || (value.certificateDurationDays as number) <= 0
      || (value.certificateDurationDays as number) > 2_147_483_647
      || !Number.isSafeInteger(value.certificateRenewBeforeDays) || (value.certificateRenewBeforeDays as number) <= 0
      || (value.certificateRenewBeforeDays as number) >= (value.certificateDurationDays as number))
    throw new Error('HTTPS returned invalid configuration/status metadata. Refresh status; do not repeat a configuration change automatically.')
  if (typeof value.hostname === 'string' && (value.hostname.length === 0 || value.hostname.length > 253)
      || value.configured !== (value.hostname !== null)
      || value.state === 'ready' && (!value.supported || !value.configured || value.httpsUrl === null))
    throw new Error('HTTPS returned inconsistent configuration/status metadata. Refresh status; do not repeat a configuration change automatically.')
  return value as HttpsAutomationStatus
}
