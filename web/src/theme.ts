// Appearance: Dark (the default, the original look), Light or System (follows the OS), chosen per browser in Account.
//
// The choice is stored unscoped in localStorage: it is a display preference of this browser, not account data, and it
// must be readable before anyone signs in so the first paint already has the right colours. The resolved theme is
// written to the root element as `data-theme` (styles.css keeps the dark tokens on `:root` and redefines them under
// `[data-theme="light"]`), and the `color-scheme` and `theme-color` metas follow it so native controls and the browser
// chrome match. System follows `prefers-color-scheme` live, and a choice made in another tab of this browser applies here too.
//
// Before the first paint, public/theme-boot.js (a classic script in index.html's <head>; the CSP admits no inline script)
// sets `data-theme` and the two metas the same way, because this entry module runs only after the first frame has been painted. main.tsx
// creates the controller, which takes over from there.

import { createContext } from 'react'

export type ThemeChoice = 'system' | 'dark' | 'light'
export type ResolvedTheme = 'dark' | 'light'

/** Deliberately outside the per-account `harness:<instance>:<user>:` keys (accountStorage.ts) and the retired `harness.`/`harness-` ones. */
export const themeStorageKey = 'harness:theme'
const themeChoices: readonly ThemeChoice[] = ['system', 'dark', 'light']

/** Browser chrome colour per theme (the `theme-color` meta); dark matches index.html and manifest.json. */
export const themeChromeColour: Readonly<Record<ResolvedTheme, string>> = { dark: '#09100f', light: '#e9eeed' }

const isChoice = (value: unknown): value is ThemeChoice => typeof value === 'string' && (themeChoices as readonly string[]).includes(value)

/** The stored choice; Dark when nothing valid is stored or storage is blocked. */
export function readThemeChoice(storage: () => Pick<Storage, 'getItem'>): ThemeChoice {
  try {
    const value = storage().getItem(themeStorageKey)
    return isChoice(value) ? value : 'dark'
  } catch {
    return 'dark'
  }
}

/** Stores the choice (Dark, the default, removes the entry). Returns false when storage is blocked: the choice then lasts this page only. */
export function writeThemeChoice(storage: () => Pick<Storage, 'setItem' | 'removeItem'>, choice: ThemeChoice): boolean {
  try {
    if (choice === 'dark') storage().removeItem(themeStorageKey)
    else storage().setItem(themeStorageKey, choice)
    return true
  } catch {
    return false
  }
}

export const resolveTheme = (choice: ThemeChoice, systemPrefersLight: boolean): ResolvedTheme =>
  choice === 'system' ? (systemPrefersLight ? 'light' : 'dark') : choice

type ThemeWindow = Pick<Window, 'matchMedia' | 'addEventListener'> & { document: Document, localStorage: Storage }

export type ThemeState = Readonly<{ choice: ThemeChoice, resolved: ResolvedTheme }>

function applyResolved(document: Document, resolved: ResolvedTheme): void {
  const root = document.documentElement
  if (root.dataset.theme !== resolved) root.dataset.theme = resolved
  document.querySelector('meta[name="color-scheme"]')?.setAttribute('content', resolved)
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', themeChromeColour[resolved])
}

/**
 * Owns the document's theme for the page's lifetime: created once by main.tsx before the first render, which applies
 * the stored choice at once, and handed to the views through ThemeContext.
 */
export class ThemeController {
  private state: ThemeState
  private readonly listeners = new Set<() => void>()
  private readonly media: MediaQueryList
  private readonly window: ThemeWindow

  constructor(window: ThemeWindow) {
    this.window = window
    this.media = window.matchMedia('(prefers-color-scheme: light)')
    const choice = readThemeChoice(() => window.localStorage)
    this.state = { choice, resolved: resolveTheme(choice, this.media.matches) }
    applyResolved(window.document, this.state.resolved)
    this.media.addEventListener('change', () => this.update(this.state.choice))
    // Another tab of this browser changed the choice (or cleared storage).
    window.addEventListener('storage', (event: StorageEvent) => {
      if (event.key === themeStorageKey || event.key === null) this.update(readThemeChoice(() => window.localStorage))
    })
  }

  /** For useSyncExternalStore: a stable object until the choice or the resolved theme changes. */
  readonly snapshot = (): ThemeState => this.state

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  /** Stores and applies a choice. Returns false when it could not be stored: it then applies to this page only. */
  choose(choice: ThemeChoice): boolean {
    const stored = writeThemeChoice(() => this.window.localStorage, choice)
    this.update(choice)
    return stored
  }

  private update(choice: ThemeChoice): void {
    const resolved = resolveTheme(choice, this.media.matches)
    if (this.state.choice === choice && this.state.resolved === resolved) return
    this.state = { choice, resolved }
    applyResolved(this.window.document, resolved)
    for (const listener of this.listeners) listener()
  }
}

/** The page's ThemeController; null only where no controller was created (isolated component renders). */
export const ThemeContext = createContext<ThemeController | null>(null)
