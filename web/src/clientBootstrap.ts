import { isRecord } from './jsonValues.ts'
import type { RuntimeSettings } from './appTypes.ts'

// GET /api/client/bootstrap: the safe projection every signed-in section uses instead of administrative
// routes (ClientBootstrapEndpoints.cs).

export const CLIENT_BOOTSTRAP_PATH = '/api/client/bootstrap'

export type ClientTrust = {
  generation: number
  phase: 'stable' | 'staging' | 'cutover' | 'cleanup' | 'blocked'
  transitionGeneration: number | null
  transitionCutoverAt: string | null
  rootNotAfter: string | null
  downloadableGenerations: number[]
  /** Only an Administrator receives a blocked transition's reason. */
  failure: string | null
}

export type ClientHttps = {
  hostname: string | null
  httpsUrl: string | null
  trust: ClientTrust | null
  roots: Array<{ generation: number; sha256: string }>
}

export type ClientBootstrap = {
  instanceId: string
  contextSettings: Pick<RuntimeSettings, 'revision' | 'goalLedgerMode'>
  languagePacks: Array<{ id: string; language: string }>
  https: ClientHttps | null
  devices: { registered: number; onTransitionRoot: number }
}

const invalid = 'Harness returned an invalid start-up response.'
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const count = (value: unknown): value is number => Number.isSafeInteger(value) && (value as number) >= 0
const nullableText = (value: unknown): value is string | null => value === null || typeof value === 'string'
const nullableDate = (value: unknown): value is string | null =>
  value === null || typeof value === 'string' && Number.isFinite(Date.parse(value))
const phases = ['stable', 'staging', 'cutover', 'cleanup', 'blocked']
const goalLedgerModes = ['disabled', 'shadow', 'activeCanary', 'active']

function decodeTrust(value: unknown): ClientTrust | null {
  if (value === null) return null
  if (!isRecord(value) || !count(value.generation) || !phases.includes(value.phase as string)
      || !(value.transitionGeneration === null || count(value.transitionGeneration))
      || !nullableDate(value.transitionCutoverAt) || !nullableDate(value.rootNotAfter) || !nullableText(value.failure)
      || !Array.isArray(value.downloadableGenerations) || !value.downloadableGenerations.every(count))
    throw new Error(invalid)
  return {
    generation: value.generation, phase: value.phase as ClientTrust['phase'], transitionGeneration: value.transitionGeneration as number | null,
    transitionCutoverAt: value.transitionCutoverAt, rootNotAfter: value.rootNotAfter,
    downloadableGenerations: value.downloadableGenerations as number[], failure: value.failure,
  }
}

function decodeHttps(value: unknown): ClientHttps | null {
  if (value === null) return null
  if (!isRecord(value) || !nullableText(value.hostname) || !nullableText(value.httpsUrl) || !Array.isArray(value.roots)) throw new Error(invalid)
  const roots = value.roots.map((root) => {
    if (!isRecord(root) || !count(root.generation) || typeof root.sha256 !== 'string') throw new Error(invalid)
    return { generation: root.generation, sha256: root.sha256 }
  })
  return { hostname: value.hostname, httpsUrl: value.httpsUrl, trust: decodeTrust(value.trust), roots }
}

export function decodeClientBootstrap(value: unknown): ClientBootstrap {
  if (!isRecord(value) || typeof value.instanceId !== 'string' || !uuid.test(value.instanceId)
      || !isRecord(value.contextSettings) || !count(value.contextSettings.revision)
      || !goalLedgerModes.includes(value.contextSettings.goalLedgerMode as string)
      || !Array.isArray(value.languagePacks) || !isRecord(value.devices)
      || !count(value.devices.registered) || !count(value.devices.onTransitionRoot))
    throw new Error(invalid)
  const languagePacks = value.languagePacks.map((pack) => {
    if (!isRecord(pack) || typeof pack.id !== 'string' || typeof pack.language !== 'string') throw new Error(invalid)
    return { id: pack.id, language: pack.language }
  })
  return {
    instanceId: value.instanceId,
    contextSettings: {
      revision: value.contextSettings.revision,
      goalLedgerMode: value.contextSettings.goalLedgerMode as RuntimeSettings['goalLedgerMode'],
    },
    languagePacks,
    https: decodeHttps(value.https),
    devices: { registered: value.devices.registered, onTransitionRoot: value.devices.onTransitionRoot },
  }
}
