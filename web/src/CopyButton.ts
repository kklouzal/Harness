import { createElement, useLayoutEffect, useRef, useState } from 'react'
import { copyText } from './copyText.ts'

// Read streamed text at activation. Disallow concurrent writes without taking
// focus away from the button when the clipboard permission prompt opens.
export function CopyButton({ text, label, className }: { text: () => string; label: string; className?: string }) {
  const [state, setState] = useState<'idle' | 'pending' | 'copied' | 'failed'>('idle')
  const timer = useRef<number | undefined>(undefined)
  const pending = useRef<AbortController | null>(null)
  useLayoutEffect(() => () => {
    pending.current?.abort()
    pending.current = null
    window.clearTimeout(timer.current)
  }, [])
  const copy = async () => {
    if (pending.current) return
    const controller = new AbortController()
    pending.current = controller
    window.clearTimeout(timer.current)
    setState('pending')
    const value = text()
    const copied = value.length > 0 && await copyText(value, undefined, controller.signal)
    if (controller.signal.aborted) return
    pending.current = null
    setState(copied ? 'copied' : 'failed')
    timer.current = window.setTimeout(() => setState('idle'), 2000)
  }
  return createElement('button', {
    'aria-label': label, className: className ? `copy-button ${className}` : 'copy-button', 'data-copy-state': state, title: label, type: 'button',
    'aria-disabled': state === 'pending' || undefined, onClick: copy,
  }, createElement('span', { 'aria-live': 'polite' }, state === 'copied' ? 'Copied' : state === 'failed' ? 'Not copied' : state === 'pending' ? 'Copying…' : 'Copy'))
}
