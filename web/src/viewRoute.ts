import { workspaceViewIds, type WorkspaceViewId } from './viewArchitecture.ts'

// The active workspace view is addressable as a hash route (#/settings), so
// browser Back/Forward move between views and a reload reopens the same view.
// Selection (agent, conversation, page) stays in same-tab session restore.

export function viewRouteHash(view: WorkspaceViewId): string {
  return `#/${view}`
}

/** The view a location hash names, or null for any other fragment (such as an
 * in-page skip-link target), which must not change the view. */
export function viewFromRouteHash(hash: string): WorkspaceViewId | null {
  if (!hash.startsWith('#/')) return null
  const name = hash.slice(2)
  return workspaceViewIds.find((view) => view === name) ?? null
}
