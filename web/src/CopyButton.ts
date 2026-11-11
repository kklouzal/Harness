import { createElement, useEffect, useRef, useState } from 'react'
import { copyText } from './copyText.ts'

/** A small "Copy" action that confirms in place ("Copied", or "Not copied" when the browser refused). `text` is read
 * when the button is used, so streamed content is copied as it is at that moment. (Plain createElement: messageBody.ts,
 * which the unit tests load without a JSX transform, uses it.) */
export function CopyButton({ text, label, className }: { text: () => string; label: string; className?: string }) {
  const [state, setState] = useState<'idle' | 'copied' | 'failed'>('idle')
  const timer = useRef<number | undefined>(undefined)
  useEffect(() => () => window.clearTimeout(timer.current), [])
  return createElement('button', {
    'aria-label': label, className: className ? `copy-button ${className}` : 'copy-button', 'data-copy-state': state, title: label, type: 'button',
    onClick: () => {
      void copyText(text()).then((copied) => {
        setState(copied ? 'copied' : 'failed')
        window.clearTimeout(timer.current)
        timer.current = window.setTimeout(() => setState('idle'), 2000)
      })
    },
  }, createElement('span', { 'aria-live': 'polite' }, state === 'copied' ? 'Copied' : state === 'failed' ? 'Not copied' : 'Copy'))
}
