import type { WorkspaceViewId } from './viewArchitecture.ts'

// Inline stroke icons on a 24-unit grid. They are decorative: every control that
// shows one keeps a text accessible name, so each icon is aria-hidden. Inline SVG
// keeps them inside the CSP (img-src 'self' forbids data: images) and needs no request.
const paths = {
  chat: 'M6.5 4h11A2.5 2.5 0 0 1 20 6.5v7a2.5 2.5 0 0 1-2.5 2.5H11l-4 3.5V16h-.5A2.5 2.5 0 0 1 4 13.5v-7A2.5 2.5 0 0 1 6.5 4z',
  clock: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM12 7.5V12l3 2',
  agent: 'M7.5 8h9a3 3 0 0 1 3 3v5a3 3 0 0 1-3 3h-9a3 3 0 0 1-3-3v-5a3 3 0 0 1 3-3zM12 8V5M12 4.5h.01M9.5 13.5h.01M14.5 13.5h.01',
  book: 'M5 5.5A2.5 2.5 0 0 1 7.5 3H19v13.5H7.5A2.5 2.5 0 0 0 5 19zM5 19a2.5 2.5 0 0 0 2.5 2.5H19v-5M9 7.5h6',
  sparkles: 'M11 3.5l1.6 4.4 4.4 1.6-4.4 1.6L11 15.5l-1.6-4.4L5 9.5l4.4-1.6zM18 14.5l.8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8z',
  link: 'M10 14a4 4 0 0 0 5.66 0l3-3a4 4 0 0 0-5.66-5.66l-1 1M14 10a4 4 0 0 0-5.66 0l-3 3a4 4 0 0 0 5.66 5.66l1-1',
  sliders: 'M4 7h9M19 7h1M4 17h3M13 17h7M16 4.8a2.2 2.2 0 1 1 0 4.4 2.2 2.2 0 0 1 0-4.4zM10 14.8a2.2 2.2 0 1 1 0 4.4 2.2 2.2 0 0 1 0-4.4z',
  help: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM9.6 9.4a2.5 2.5 0 0 1 4.8.9c0 1.7-2.4 2.2-2.4 3.7M12 16.8h.01',
  plus: 'M12 5v14M5 12h14',
  chevronRight: 'M9.5 6l6 6-6 6',
  chevronDown: 'M6 9.5l6 6 6-6',
  back: 'M19 12H5M11 6l-6 6 6 6',
  paperclip: 'M20 11.5l-7.8 7.8a5 5 0 0 1-7.07-7.07l8.13-8.13a3.33 3.33 0 0 1 4.71 4.71l-8.13 8.13a1.67 1.67 0 0 1-2.36-2.36l7.5-7.5',
  send: 'M12 19V5M6 11l6-6 6 6',
  menu: 'M4 7h16M4 12h16M4 17h16',
  close: 'M6 6l12 12M18 6L6 18',
  terminal: 'M4.5 5h15A1.5 1.5 0 0 1 21 6.5v11a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 17.5v-11A1.5 1.5 0 0 1 4.5 5zM7 9.5l3 2.5-3 2.5M12.5 15h4',
} as const

export type IconName = keyof typeof paths

export function Icon({ name, className }: { name: IconName; className?: string }) {
  return (
    <svg aria-hidden="true" className={className ? `icon ${className}` : 'icon'} fill="none" focusable="false"
      stroke="currentColor" strokeLinecap="round" strokeLinejoin="round" strokeWidth="1.75" viewBox="0 0 24 24">
      <path d={paths[name]} />
    </svg>
  )
}

/** The icon that identifies each workspace view in primary navigation. */
export const workspaceViewIcons: Record<WorkspaceViewId, IconName> = {
  chat: 'chat',
  cron: 'clock',
  agents: 'agent',
  'memory-wiki': 'book',
  'skill-library': 'sparkles',
  'channel-bindings': 'link',
  settings: 'sliders',
  help: 'help',
}

/** The Harness mark (web/public/favicon.svg) drawn inline so it inherits theme colors. */
export function BrandMark() {
  return (
    <svg aria-hidden="true" className="brand-mark" focusable="false" viewBox="0 0 64 64">
      <rect fill="var(--color-brand-tile)" height="64" rx="15" width="64" />
      <path d="M18 15h8v13h12V15h8v34h-8V36H26v13h-8z" fill="var(--color-accent)" />
    </svg>
  )
}
