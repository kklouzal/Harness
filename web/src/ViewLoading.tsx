import { Component, Suspense, type ErrorInfo, type ReactNode } from 'react'
import { workspaceClasses } from './viewArchitecture.ts'

/** Placeholder while a code-split workspace view's module loads. */
export function ViewLoading({ label }: { label: string }) {
  return (
    <div aria-busy="true" className={workspaceClasses.empty} role="status">
      <p className="muted">Loading {label}…</p>
    </div>
  )
}

type BoundaryProps = {
  label: string
  children: ReactNode
  /** Places the loading and failure states where the view would be (a rail or inspector slot). */
  wrap?: ((content: ReactNode) => ReactNode) | undefined
}

/**
 * Contains a code-split view's load or render failure to that view. A chunk can
 * become unavailable after a deployment replaces hashed assets while this tab
 * stays open; React.lazy keeps that rejection, so recovery is a full reload.
 */
class ViewErrorBoundary extends Component<BoundaryProps, { failed: boolean }> {
  override state = { failed: false }

  static getDerivedStateFromError(): { failed: boolean } {
    return { failed: true }
  }

  override componentDidCatch(error: unknown, info: ErrorInfo): void {
    console.error(`${this.props.label} view failed`, error, info.componentStack)
  }

  override render(): ReactNode {
    if (!this.state.failed) return this.props.children
    const failure = (
      <div className={workspaceClasses.empty} role="alert">
        <h2>{this.props.label} is unavailable</h2>
        <p className="muted">This view could not be loaded. Reload Harness to try again.</p>
        <button onClick={() => window.location.reload()} type="button">Reload Harness</button>
      </div>
    )
    return this.props.wrap ? this.props.wrap(failure) : failure
  }
}

/** Suspense plus failure containment for one lazily loaded workspace view. */
export function LazyView({ label, children, wrap }: BoundaryProps) {
  const loading = <ViewLoading label={label} />
  return (
    <ViewErrorBoundary label={label} wrap={wrap}>
      <Suspense fallback={wrap ? wrap(loading) : loading}>{children}</Suspense>
    </ViewErrorBoundary>
  )
}
