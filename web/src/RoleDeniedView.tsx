import { viewRouteHash } from './viewRoute.ts'
import { WorkspaceEmptyState } from './AppPrimitives.tsx'
import { userWorkViewsText, workspaceViews, type WorkspaceViewId } from './viewArchitecture.ts'

/** A manually entered administrative address. It names the section and nothing from inside it, and loads nothing. */
export function RoleDeniedView({ view }: { view: WorkspaceViewId }) {
  return <WorkspaceEmptyState announce title={`${workspaceViews[view].label} requires an Administrator`}
    description={`Your account does not manage this Harness's shared configuration. An Administrator can change it for you. Your own work is under ${userWorkViewsText()}.`}>
    <a href={viewRouteHash('account')}>Open your account</a>
  </WorkspaceEmptyState>
}
