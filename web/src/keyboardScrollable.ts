// INTEGRATION SEAM: the logic workstream (branch webaudit/logic) exports the
// same-named, same-contract `KeyboardScrollable` from messageBody.ts. When both
// land, import it from './messageBody.ts' in AppPrimitives.tsx and HelpView.tsx
// and delete this module; it exists only so this branch shares that policy now.
import { createElement, useEffect, useRef, useState, type ReactNode } from 'react'

const overflows = (element: HTMLElement) =>
  element.scrollWidth > element.clientWidth || element.scrollHeight > element.clientHeight

/** A block that becomes a named, keyboard-focusable region only while its content
 * overflows (WCAG 2.1.1 scrollable regions). Overflow is read on resize via
 * ResizeObserver and, when `contentKey` changes, in the next animation frame. */
export function KeyboardScrollable({ as, label, className, contentKey, children, ...props }: {
  as: 'pre' | 'div'; label: string; className?: string | undefined; contentKey?: unknown; children?: ReactNode
} & Record<string, unknown>): ReactNode {
  const ref = useRef<HTMLElement>(null)
  const [scrollable, setScrollable] = useState(false)
  useEffect(() => {
    const element = ref.current
    if (!element) return
    const observer = new ResizeObserver(() => setScrollable(overflows(element)))
    observer.observe(element)
    return () => observer.disconnect()
  }, [])
  useEffect(() => {
    const element = ref.current
    if (!element) return
    const frame = requestAnimationFrame(() => setScrollable(overflows(element)))
    return () => cancelAnimationFrame(frame)
  }, [contentKey])
  return createElement(as, {
    ...props, ref, ...(className ? { className } : {}),
    ...(scrollable ? { tabIndex: 0, role: 'region', 'aria-label': label } : {}),
  }, children)
}
