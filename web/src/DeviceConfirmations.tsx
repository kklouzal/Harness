import { lazy } from 'react'
import type { DeviceConfirmation } from './deviceProtections.ts'
import { useDeviceToolConfirmations, useDeviceUnhostedConfirmations } from './mcpLiveActivity.ts'
import { LazyView } from './ViewLoading.tsx'

// The card loads with the first pending confirmation: most transcripts never show one.
const DeviceConfirmationCard = lazy(() => import('./DeviceConfirmationCard.tsx').then(module => ({ default: module.DeviceConfirmationCard })))

function Cards({ items }: { items: readonly DeviceConfirmation[] }) {
  if (items.length === 0) return null
  return <LazyView label="Device approval">{items.map(item => <DeviceConfirmationCard confirmation={item} key={item.id} />)}</LazyView>
}

/** The pending device confirmations of one tool execution the transcript shows, beside its tool group. */
export function DeviceToolConfirmations({ toolExecutionId }: { toolExecutionId: string }) {
  return <Cards items={useDeviceToolConfirmations(toolExecutionId)} />
}

/** Pending device confirmations whose tool execution is not in the shown transcript: at the end of the live tail. */
export function DeviceUnhostedConfirmations() {
  return <Cards items={useDeviceUnhostedConfirmations()} />
}
