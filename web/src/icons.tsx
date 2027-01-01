import type { WorkspaceViewId } from './viewArchitecture.ts'

// Inline stroke icons on a 24-unit grid. They are decorative: every control that
// shows one keeps a text accessible name, so each icon is aria-hidden. Inline SVG
// keeps them inside the CSP (img-src 'self' forbids data: images) and needs no request.
const paths = {
  menu: 'M4 6h16M4 12h16M4 18h16',
  send: 'M12 20V4M5 11l7-7 7 7',
  context: 'M4 6l8-3 8 3-8 3-8-3zM4 11l8 3 8-3M4 16l8 3 8-3',
  chat: 'M6.5 4h11A2.5 2.5 0 0 1 20 6.5v7a2.5 2.5 0 0 1-2.5 2.5H11l-4 3.5V16h-.5A2.5 2.5 0 0 1 4 13.5v-7A2.5 2.5 0 0 1 6.5 4z',
  checkCircle: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM8 12l2.6 2.6L16 9.2',
  clock: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM12 7.5V12l3 2',
  agent: 'M7.5 8h9a3 3 0 0 1 3 3v5a3 3 0 0 1-3 3h-9a3 3 0 0 1-3-3v-5a3 3 0 0 1 3-3zM12 8V5M12 4.5h.01M9.5 13.5h.01M14.5 13.5h.01',
  monitor: 'M4.5 4.5h15A1.5 1.5 0 0 1 21 6v9.5a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 15.5V6a1.5 1.5 0 0 1 1.5-1.5zM8.5 20.5h7M12 17v3.5',
  book: 'M5 5.5A2.5 2.5 0 0 1 7.5 3H19v13.5H7.5A2.5 2.5 0 0 0 5 19zM5 19a2.5 2.5 0 0 0 2.5 2.5H19v-5M9 7.5h6',
  sparkles: 'M11 3.5l1.6 4.4 4.4 1.6-4.4 1.6L11 15.5l-1.6-4.4L5 9.5l4.4-1.6zM18 14.5l.8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8z',
  link: 'M10 14a4 4 0 0 0 5.66 0l3-3a4 4 0 0 0-5.66-5.66l-1 1M14 10a4 4 0 0 0-5.66 0l-3 3a4 4 0 0 0 5.66 5.66l1-1',
  gear: 'M10 2.5h4l.6 2.6 1.5.7 2.3-1.4 2.2 2.2-1.4 2.3.7 1.5 2.6.6v3l-2.6.6-.7 1.5 1.4 2.3-2.2 2.2-2.3-1.4-1.5.7-.6 2.6h-4l-.6-2.6-1.5-.7-2.3 1.4-2.2-2.2 1.4-2.3-.7-1.5-2.6-.6v-3l2.6-.6.7-1.5-1.4-2.3 2.2-2.2 2.3 1.4 1.5-.7.6-2.6zM12 9.2a3.3 3.3 0 1 0 0 6.6 3.3 3.3 0 0 0 0-6.6z',
  sliders: 'M4 7h9M19 7h1M4 17h3M13 17h7M16 4.8a2.2 2.2 0 1 1 0 4.4 2.2 2.2 0 0 1 0-4.4zM10 14.8a2.2 2.2 0 1 1 0 4.4 2.2 2.2 0 0 1 0-4.4z',
  help: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM9.6 9.4a2.5 2.5 0 0 1 4.8.9c0 1.7-2.4 2.2-2.4 3.7M12 16.8h.01',
  account: 'M12 3.5a4.5 4.5 0 1 1 0 9 4.5 4.5 0 0 1 0-9zM4.5 20.5c.8-3.8 3.8-6 7.5-6s6.7 2.2 7.5 6',
  plus: 'M12 5v14M5 12h14',
  chevronDown: 'M6 9.5l6 6 6-6',
  back: 'M19 12H5M11 6l-6 6 6 6',
  paperclip: 'M20 11.5l-7.8 7.8a5 5 0 0 1-7.07-7.07l8.13-8.13a3.33 3.33 0 0 1 4.71 4.71l-8.13 8.13a1.67 1.67 0 0 1-2.36-2.36l7.5-7.5',
  chevronRight: 'M9.5 6l6 6-6 6',
  close: 'M6.5 6.5l11 11M17.5 6.5l-11 11',
  code: 'M8.5 7.5L4 12l4.5 4.5M15.5 7.5L20 12l-4.5 4.5M13.5 5l-3 14',
  branch: 'M7 8v8M7 3.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM7 16.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM17 5.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM17 9.5c0 4.5-10 2.5-10 7',
  pullRequest: 'M6 8v8M6 3.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM6 16.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM18 16.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4zM18 16.5V9a2.5 2.5 0 0 0-2.5-2.5H11M13.5 4L11 6.5 13.5 9',
  checkpoint: 'M12 3v5.5M12 15.5V21M12 8.5a3.5 3.5 0 1 1 0 7 3.5 3.5 0 0 1 0-7z',
  diff: 'M12 7v6M9 10h6M9 16.5h6M6 3.5h12A1.5 1.5 0 0 1 19.5 5v14a1.5 1.5 0 0 1-1.5 1.5H6A1.5 1.5 0 0 1 4.5 19V5A1.5 1.5 0 0 1 6 3.5z',
  folder: 'M3.5 7A1.5 1.5 0 0 1 5 5.5h4l2 2h8A1.5 1.5 0 0 1 20.5 9v8.5A1.5 1.5 0 0 1 19 19H5a1.5 1.5 0 0 1-1.5-1.5z',
  file: 'M7 3.5h6.5L18.5 8.5V19A1.5 1.5 0 0 1 17 20.5H7A1.5 1.5 0 0 1 5.5 19V5A1.5 1.5 0 0 1 7 3.5zM13.5 3.5v5h5',
  terminal: 'M4.5 6.5l5 5-5 5M11.5 17.5h8',
  console: 'M4.5 5h15A1.5 1.5 0 0 1 21 6.5v11a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 17.5v-11A1.5 1.5 0 0 1 4.5 5zM7 9.5l2.5 2.5L7 14.5M12 14.5h4.5',
  sort: 'M4 6.5h9M4 12h6.5M4 17.5h4M17 5.5v13M13.5 15l3.5 3.5 3.5-3.5',
  refresh: 'M19.5 12a7.5 7.5 0 1 1-2.2-5.3M19.5 4.5v4h-4',
  rewind: 'M4.5 12a7.5 7.5 0 1 0 2.2-5.3M4.5 4.5v4h4M12 8.5V12l2.5 1.5',
  redo: 'M20 9.5H9.5a5 5 0 0 0 0 10H13M16 5.5l4 4-4 4',
  external: 'M14 4h6v6M20 4l-8.5 8.5M18 14v4.5a1.5 1.5 0 0 1-1.5 1.5h-11A1.5 1.5 0 0 1 4 18.5v-11A1.5 1.5 0 0 1 5.5 6H10',
  warning: 'M12 4.5l8.5 15h-17zM12 10.5v4M12 17h.01',
  problems: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM12 7.5v5M12 16h.01',
  feedback: 'M5 4.5h14A1.5 1.5 0 0 1 20.5 6v9A1.5 1.5 0 0 1 19 16.5h-7l-4.5 3.5v-3.5H5A1.5 1.5 0 0 1 3.5 15V6A1.5 1.5 0 0 1 5 4.5zM12 7.5v4M12 13.8h.01',
  chart: 'M4 20.5h16M7 17v-5M11.5 17V7M16 17v-8M20 17v-3',
  search: 'M10.5 4a6.5 6.5 0 1 1 0 13 6.5 6.5 0 0 1 0-13zM15.3 15.3L20 20',
  camera: 'M4.5 7.5h3l1.5-2h6l1.5 2h3A1.5 1.5 0 0 1 21 9v9a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 18V9a1.5 1.5 0 0 1 1.5-1.5zM12 10a3.25 3.25 0 1 1 0 6.5 3.25 3.25 0 0 1 0-6.5z',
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
  devices: 'monitor',
  'memory-wiki': 'book',
  'skill-library': 'sparkles',
  usage: 'chart',
  account: 'account',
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
