import { Component, createContext, Suspense, use, useEffect, useState, type ComponentType, type ErrorInfo, type ReactNode } from 'react'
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

/** What a splitView shows while its file is on its way: the loading state of the LazyView around it. */
const LoadingState = createContext<ReactNode>(null)

/** The loading state plus failure containment for one lazily loaded workspace view (splitView, or lazy). */
export function LazyView({ label, children, wrap }: BoundaryProps) {
  const loading = wrap ? wrap(<ViewLoading label={label} />) : <ViewLoading label={label} />
  return (
    <ViewErrorBoundary label={label} wrap={wrap}>
      <LoadingState value={loading}><Suspense fallback={loading}>{children}</Suspense></LoadingState>
    </ViewErrorBoundary>
  )
}

/**
 * A view in a file of its own, for one place inside a LazyView. `prepare` fetches the file ahead, when the pointer or
 * the focus reaches what opens the view; a view whose file is there renders at once. React.lazy cannot do that: it
 * suspends even then, and React keeps a Suspense fallback on the page for 300 ms.
 */
export function splitView<Props extends object>(load: () => Promise<ComponentType<Props>>): ComponentType<Props> & { prepare: () => void } {
  let view: ComponentType<Props> | null = null
  let arriving: Promise<ComponentType<Props>> | null = null
  const arrive = () => arriving ??= load().then((loaded) => view = loaded, (reason: unknown) => {
    arriving = null
    throw reason
  })
  function SplitView(props: Props) {
    const [View, setView] = useState(() => view)
    const loading = use(LoadingState)
    useEffect(() => {
      if (View) return
      let shown = true
      void arrive().then(
        (loaded) => { if (shown) setView(() => loaded) },
        // Thrown while rendering, so that the boundary of the LazyView contains it.
        (reason: unknown) => { if (shown) setView(() => { throw reason }) })
      return () => { shown = false }
    }, [View])
    return View ? <View {...props} /> : loading
  }
  return Object.assign(SplitView, { prepare: () => { void arrive().catch(() => {}) } })
}
